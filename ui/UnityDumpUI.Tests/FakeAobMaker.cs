// FakeAobMaker.cs — stand-ins for AOBMaker: an IAobMakerBridge that records calls,
// an IAobMakerAppClient with scripted answers, and a raw pipe server.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.Tests;

internal sealed class FakeAobMakerBridge : IAobMakerBridge
{
    public bool IsAvailable { get; private set; } = true;
    public event EventHandler<bool>? AvailabilityChanged;

    public bool Available { get; set; } = true;
    public AobMakerResult CreateResult   { get; set; } = new(AobMakerOutcome.Ok);
    public AobMakerResult TreeResult     { get; set; } = new(AobMakerOutcome.Ok);
    public AobMakerResult NavigateResult { get; set; } = new(AobMakerOutcome.Ok);
    /// <summary>Runs before a script create answers; lets a test hold or cancel it.</summary>
    public Func<CancellationToken, Task<AobMakerResult>>? OnCreateScript { get; set; }
    public Dictionary<string, AobMakerResult> FileResultFor { get; } = new(StringComparer.Ordinal);

    public int CheckAvailabilityCount { get; private set; }
    public List<(string FileName, string Content)> Files { get; } = new();
    public List<(string Description, string Script, bool AutoActivate)> Scripts { get; } = new();
    /// <summary>The folder each script create went into; null = the root.</summary>
    public List<string?> Folders { get; } = new();
    public string? PushFolder { get; set; }
    /// <summary>What CE has open; null = the plugin cannot say.</summary>
    public CeAttachedProcess? Attached { get; set; }
    public int AttachQuestions { get; private set; }
    public Action? OnAttachQuestion { get; set; }
    public int Exclusive { get; private set; }
    public List<(string Description, IReadOnlyList<AaScriptChildRecord> Records)> ScriptsWithRecords { get; } = new();
    public List<(string Description, IReadOnlyList<CeRecordNode> Nodes)> Trees { get; } = new();
    public List<string> Navigations { get; } = new();

    public Task<bool> CheckAvailabilityAsync(CancellationToken ct = default)
    {
        ++CheckAvailabilityCount;
        IsAvailable = Available;
        AvailabilityChanged?.Invoke(this, IsAvailable);
        return Task.FromResult(Available);
    }

    public Task<AobMakerResult> InjectTableFileAsync(string fileName, string content, CancellationToken ct = default)
    {
        Files.Add((fileName, content));
        return Task.FromResult(FileResultFor.TryGetValue(fileName, out AobMakerResult? r)
            ? r : new AobMakerResult(AobMakerOutcome.Ok));
    }

    public Task<CeAttachedProcess?> GetAttachedProcessAsync(CancellationToken ct = default)
    {
        ++AttachQuestions; OnAttachQuestion?.Invoke();
        return Task.FromResult(Attached);
    }

    /// <summary>What the plugin says it can do; null = it did not answer.</summary>
    public IReadOnlyList<string>? Features { get; set; } = Array.Empty<string>();
    private bool _exclusive;

    public Task<IReadOnlyList<string>?> GetFeaturesAsync(CancellationToken ct = default)
    {
        // The real bridge would wait for itself for ever.
        if (_exclusive) throw new InvalidOperationException("the bridge was called inside RunExclusiveAsync");
        return Task.FromResult(Features);
    }

    public async Task<T> RunExclusiveAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
    {
        ++Exclusive;
        _exclusive = true;
        try { return await work(); }
        finally { _exclusive = false; }
    }

    public Task<AobMakerResult> CreateAAScriptAsync(string description, string script, bool autoActivate = false,
                                                    bool atRoot = false, CancellationToken ct = default)
    {
        Folders.Add(atRoot ? null : PushFolder);
        Scripts.Add((description, script, autoActivate));
        return OnCreateScript is { } f ? f(ct) : Task.FromResult(CreateResult);
    }

    public Task<AobMakerResult> CreateAAScriptWithRecordsAsync(string description, string script,
        IReadOnlyList<AaScriptChildRecord> records, bool autoActivate = false, bool hideChildren = true,
        CancellationToken ct = default)
    {
        Folders.Add(PushFolder);
        ScriptsWithRecords.Add((description, records));
        return Task.FromResult(CreateResult);
    }

    public Task<AobMakerResult> CreateRecordTreeAsync(string description, IReadOnlyList<CeRecordNode> nodes,
                                                      CancellationToken ct = default)
    {
        Trees.Add((description, nodes));
        return Task.FromResult(TreeResult);
    }

    public Task<AobMakerResult> CreateMemoryRecordAsync(string description, string address, CeValueType valueType,
        bool isSigned = false, CancellationToken ct = default) => Task.FromResult(CreateResult);

    public Task<AobMakerResult> NavigateHexViewAsync(string hexAddress, CancellationToken ct = default) => Go(hexAddress);
    public Task<AobMakerResult> NavigateDisassemblerAsync(string hexAddress, CancellationToken ct = default) => Go(hexAddress);

    private Task<AobMakerResult> Go(string address)
    {
        Navigations.Add(address);
        return Task.FromResult(NavigateResult);
    }
}

internal sealed class FakeAobMakerApp : IAobMakerAppClient
{
    public bool IsAvailable { get; set; } = true;
#pragma warning disable CS0067 // required by the interface
    public event EventHandler<bool>? AvailabilityChanged;
#pragma warning restore CS0067
    public Func<string, GenerateAobResult> Answer { get; set; } =
        _ => GenerateAobResult.Fail(GenerateAobFailure.Failed, "no answer scripted");
    public List<string> Requests { get; } = new();

    public Task<bool> CheckAvailabilityAsync(CancellationToken ct = default) => Task.FromResult(IsAvailable);

    public Task<GenerateAobResult> GenerateAobAsync(string module, string address, uint? processId = null,
                                                    string? processName = null, CancellationToken ct = default)
    {
        Requests.Add(address);
        return Task.FromResult(Answer(address));
    }

    public CeTableImportResult ImportResult { get; set; } = new() { Created = 1 };
    /// <summary>Answers instead of <see cref="ImportResult"/> when set.</summary>
    public Func<string, CeTableImportResult>? OnImport { get; set; }
    public int? BuildNumber { get; set; }
    public int BuildQuestions { get; private set; }

    public Task<int?> GetBuildNumberAsync(CancellationToken ct = default)
    {
        ++BuildQuestions;
        return Task.FromResult(BuildNumber);
    }
    public List<string> Imports { get; } = new();

    public Task<CeTableImportResult> ImportCheatTableXmlAsync(string xml, string description, CancellationToken ct = default)
    {
        Imports.Add(xml);
        return Task.FromResult(OnImport is { } f ? f(xml) : ImportResult);
    }
}

/// <summary>A one-instance server that answers each connection's request with the
/// text a handler returns. A null answer closes the connection without a reply.</summary>
internal sealed class RawPipeServer : IAsyncDisposable
{
    /// <summary>A time limit for a request that gets its answer: on a loaded machine the
    /// server can take seconds to answer, and to listen again after a connection.</summary>
    public const int PatientMs = 60_000;

    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public string Name { get; } = $"AobMakerTest_{Guid.NewGuid():N}";
    public List<string> Requests { get; } = new();
    /// <summary>Every connection, a probe's included.</summary>
    public int Connections;

    public RawPipeServer(Func<string, CancellationToken, Task<string?>> handler) => _loop = RunAsync(handler);

    public static RawPipeServer Replying(params string?[] replies)
    {
        int next = 0;
        return new RawPipeServer((_, _) => Task.FromResult(
            replies[Math.Min(Interlocked.Increment(ref next) - 1, replies.Length - 1)]));
    }

    private async Task RunAsync(Func<string, CancellationToken, Task<string?>> handler)
    {
        CancellationToken ct = _stop.Token;
        await using var server = new NamedPipeServerStream(
            Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(ct);
                Interlocked.Increment(ref Connections);
                byte[] prefix = new byte[4];
                await server.ReadExactlyAsync(prefix, ct);
                byte[] body = new byte[BitConverter.ToUInt32(prefix)];
                await server.ReadExactlyAsync(body, ct);
                string request = Encoding.UTF8.GetString(body);
                lock (Requests) Requests.Add(request);
                string? reply = await handler(request, ct);
                if (reply is not null)
                {
                    byte[] payload = Encoding.UTF8.GetBytes(reply);
                    await server.WriteAsync(BitConverter.GetBytes((uint)payload.Length), ct);
                    await server.WriteAsync(payload, ct);
                    server.WaitForPipeDrain();
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* client left */ }
            try { server.Disconnect(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { /* going away anyway */ }
    }
}
