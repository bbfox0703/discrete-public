// TeleportFakePipe.cs — shared fake-named-pipe harness for the Teleport wire
// tests. Answers a QUEUE of canned callMethod responses in order (so a
// multi-RPC orchestration can be driven end-to-end) and captures every request
// line for assertions. Same idiom as CallMethodMainThreadTests.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.Tests;

internal sealed class TeleportFakePipe : IAsyncDisposable
{
    public BackendAdapter Adapter { get; private set; } = null!;
    public Task<List<string>> ServerTask { get; private set; } = null!;
    /// <summary>For <see cref="BackendAdapter.ReplacePipe"/> on another harness's adapter:
    /// the same UI, now talking to this process.</summary>
    public PipeClient Client => _client;
    /// <summary>Requests that came after the last canned answer. They are answered with an
    /// error, because a client left waiting would hang the test run, and disposing the harness
    /// throws, because no test expects them.</summary>
    public IReadOnlyList<string> Unexpected { get { lock (_unexpected) return _unexpected.ToArray(); } }
    private readonly List<string> _unexpected = new();
    private NamedPipeServerStream _server = null!;
    private PipeClient _client = null!;

    /// <param name="beforeAnswer">Awaited with the index of a request before its answer goes
    /// out, to hold one back.</param>
    public static async Task<TeleportFakePipe> StartAsync(
        IReadOnlyList<string> responses, CancellationToken ct, Func<int, Task>? beforeAnswer = null)
    {
        var fp = new TeleportFakePipe();
        string pipeName = $"DiscreteUITest_TP_{Guid.NewGuid():N}";
        fp._server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        fp._client = new PipeClient(pipeName);

        Task waitConn = fp._server.WaitForConnectionAsync(ct);
        await fp._client.ConnectAsync(timeoutMs: 2000, ct).ConfigureAwait(true);
        await waitConn.ConfigureAwait(true);

        var reader = new StreamReader(fp._server, Encoding.UTF8, false, 4096, leaveOpen: true);
        var writer = new StreamWriter(fp._server, new UTF8Encoding(false), 4096, leaveOpen: true)
        { NewLine = "\n", AutoFlush = true };
        Task<List<string>> answers = Task.Run(async () =>
        {
            var requests = new List<string>();
            foreach (string resultJson in responses)
            {
                string requestLine = (await reader.ReadLineAsync(ct).ConfigureAwait(false))!;
                requests.Add(requestLine);
                if (beforeAnswer is not null) await beforeAnswer(requests.Count - 1).ConfigureAwait(false);
                await writer.WriteLineAsync(WrapEnvelope(requestLine, resultJson)).ConfigureAwait(false);
            }
            return requests;
        }, ct);
        fp.ServerTask = answers.WaitAsync(TimeSpan.FromSeconds(30), ct);
        _ = fp.AnswerUnexpectedAsync(answers, reader, writer, ct);

        fp.Adapter = new BackendAdapter(fp._client);
        return fp;
    }

    private async Task AnswerUnexpectedAsync(Task answers, StreamReader reader, StreamWriter writer, CancellationToken ct)
    {
        try
        {
            await answers.ConfigureAwait(false);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } requestLine)
            {
                lock (_unexpected) _unexpected.Add(requestLine);
                await writer.WriteLineAsync(WrapEnvelope(requestLine,
                    """{ "ok": false, "error": "TeleportFakePipe has no answer left" }""")).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException
            or InvalidOperationException or JsonException) { /* the test is over */ }
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync().ConfigureAwait(true);
        await _server.DisposeAsync().ConfigureAwait(true);
        if (Unexpected.Count > 0)
            throw new InvalidOperationException(
                "Requests after the last canned answer:\n" + string.Join('\n', Unexpected));
    }

    public static string WrapEnvelope(string requestLine, string resultJson)
    {
        using var reqDoc = JsonDocument.Parse(requestLine);
        int id = reqDoc.RootElement.GetProperty("id").GetInt32();
        using var resultDoc = JsonDocument.Parse(resultJson);
        return $"{{\"id\":{id},\"result\":{JsonSerializer.Serialize(resultDoc.RootElement)}}}";
    }

    /// <summary>The RPC params object ({ assembly, namespace, name, method, args, ... }).</summary>
    public static JsonElement Params(string requestLine)
    {
        using var doc = JsonDocument.Parse(requestLine);
        return doc.RootElement.GetProperty("args").Clone();
    }
}
