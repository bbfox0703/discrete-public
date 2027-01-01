// CommandPipe.cs — a fake game that answers each request by its command, as often as it is
// asked: for view models that poll, where the number of requests is not known beforehand.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.Tests;

internal sealed class CommandPipe : IAsyncDisposable
{
    private readonly NamedPipeServerStream _server;
    private readonly PipeClient _client;
    private readonly CancellationTokenSource _stop = new();
    private Task _serve = Task.CompletedTask;

    public BackendAdapter Adapter { get; }

    /// <summary>For <see cref="BackendAdapter.ReplacePipe"/> on another harness's adapter.</summary>
    public PipeClient Client => _client;

    /// <summary>The requests so far: the command and its args.</summary>
    public ConcurrentQueue<(string Cmd, JsonElement Args)> Seen { get; } = new();

    private CommandPipe()
    {
        string name = $"DiscreteUITest_CMD_{Guid.NewGuid():N}";
        _server = new NamedPipeServerStream(
            name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _client = new PipeClient(name);
        Adapter = new BackendAdapter(_client);
    }

    /// <param name="answer">The result JSON, on one line, for a command and its args.</param>
    public static async Task<CommandPipe> StartAsync(Func<string, JsonElement, Task<string>> answer)
    {
        var game = new CommandPipe();
        Task connected = game._server.WaitForConnectionAsync(game._stop.Token);
        await game._client.ConnectAsync(5000, CancellationToken.None).ConfigureAwait(true);
        await connected.ConfigureAwait(true);
        game._serve = Task.Run(() => game.ServeAsync(answer));
        return game;
    }

    private async Task ServeAsync(Func<string, JsonElement, Task<string>> answer)
    {
        try
        {
            using var reader = new StreamReader(_server, Encoding.UTF8, false, 4096, leaveOpen: true);
            while (await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false) is { } line)
            {
                using JsonDocument req = JsonDocument.Parse(line);
                string cmd = req.RootElement.GetProperty("cmd").GetString()!;
                JsonElement args = req.RootElement.TryGetProperty("args", out JsonElement a) ? a.Clone() : default;
                Seen.Enqueue((cmd, args));
                string result = await answer(cmd, args).WaitAsync(_stop.Token).ConfigureAwait(false);
                byte[] reply = new UTF8Encoding(false).GetBytes(
                    $"{{\"id\":{req.RootElement.GetProperty("id").GetRawText()},\"result\":{result}}}\n");
                await _server.WriteAsync(reply, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        { /* the test is over */ }
    }

    /// <summary>The game is gone: its end of the pipe breaks.</summary>
    public void Exit() => _server.Dispose();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _serve.ConfigureAwait(false);
        await _client.DisposeAsync().ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
    }
}
