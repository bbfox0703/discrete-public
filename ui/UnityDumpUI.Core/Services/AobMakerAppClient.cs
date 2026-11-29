// AobMakerAppClient.cs — client for the AOBMaker *standalone app*.
//
// Distinct from AobMakerBridge (the AOBMaker *CE plugin* on
// \\.\pipe\AOBMakerCEBridge). The standalone app listens on \\.\pipe\AOBMaker;
// this client uses one command of it:
//
//   GenerateAob — module + address → a UNIQUE AOB (Mode D). The app attaches
//                 to the target game (usermode ReadProcessMemory), seeds Iced
//                 on the requested instruction, and expands the pattern until
//                 it matches exactly once in the module. Takes a few seconds.
//
// The app answers GenerateAob only for the same Windows user at the same or a
// higher integrity level than its own; otherwise the reply's message starts with
// "Rejected:". The pipe itself is open to everyone, so a successful probe does
// not mean a request will be served.
//
// Transport and overlap rules: AobMakerPipe.cs.

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services;

/// <summary>Why the app gave no unique AOB.</summary>
public enum GenerateAobFailure
{
    None,
    NotRunning,
    Busy,
    /// <summary>The app's caller check failed: lower integrity level, or another user.</summary>
    Rejected,
    /// <summary>The address is not in executable memory.</summary>
    NotCode,
    TimedOut,
    NoReply,
    Cancelled,
    /// <summary>The app tried and said no; <see cref="GenerateAobResult.Message"/> is its text.</summary>
    Failed,
}

/// <summary>
/// Result of a <see cref="IAobMakerAppClient.GenerateAobAsync"/> call. Mirrors
/// the <c>GenerateAobResult</c> response documented in AOBMaker's pipe spec.
/// </summary>
public sealed class GenerateAobResult
{
    /// <summary>True when the app found a unique AOB.</summary>
    public bool    Success { get; init; }

    public GenerateAobFailure Failure { get; init; }

    /// <summary>The AOB pattern (space-separated hex bytes / <c>??</c> wildcards). Null on failure.</summary>
    public string? Aob { get; init; }

    /// <summary>
    /// Byte offset from the AOB start to the requested address: Mode D may
    /// extend the pattern backwards to cover the function prologue, so the
    /// requested (method-entry) address can sit inside the pattern. Recover it
    /// as <c>matchAddress + InjectionOffset</c>.
    /// </summary>
    public int     InjectionOffset { get; init; }

    /// <summary>Number of module hits for the pattern (<c>1</c> = unique).</summary>
    public int     MatchCount { get; init; }

    /// <summary>Resolved module name (e.g. <c>GameAssembly.dll</c>).</summary>
    public string? Module { get; init; }

    /// <summary>Human-readable message / error reason.</summary>
    public string? Message { get; init; }

    public static GenerateAobResult Fail(GenerateAobFailure failure, string? message = null) =>
        new() { Success = false, Failure = failure, Message = message };

    /// <summary>True when the next address would fail the same way, so asking again
    /// for it only costs time.</summary>
    public bool FailureIsAboutTheApp =>
        Failure is not (GenerateAobFailure.None or GenerateAobFailure.NotCode or GenerateAobFailure.Failed);

    /// <summary>Why there is no unique AOB, and what to do about it. One sentence or
    /// two, without line breaks of its own.</summary>
    public string DescribeFailure() => Failure switch
    {
        GenerateAobFailure.NotRunning => "the AOBMaker app is not running.",
        GenerateAobFailure.Busy       => "the AOBMaker app is busy with another request; try again when it is done.",
        GenerateAobFailure.Rejected   =>
            $"the AOBMaker app refused this caller ({Message}). Run DiscreteUI and AOBMaker at the same elevation "
            + "(both as administrator, or neither), under the same Windows user.",
        GenerateAobFailure.TimedOut   => "the AOBMaker app did not answer in time.",
        GenerateAobFailure.NoReply    => "the AOBMaker app closed the connection without a usable reply.",
        GenerateAobFailure.Cancelled  => "the request was cancelled.",
        _                             => $"AOBMaker app: {Message ?? "it gave no reason"}",
    };
}

/// <summary>
/// Client for the AOBMaker standalone app's <c>GenerateAob</c> pipe command.
/// Never throws on a connect / IO / timeout failure — the app is an OPTIONAL
/// enhancement (the DLL method-prologue pattern is the fallback).
/// </summary>
public interface IAobMakerAppClient
{
    /// <summary>Cached availability from the most recent pipe operation. Says the app
    /// is running, not that it will serve a request.</summary>
    bool IsAvailable { get; }

    /// <summary>Fires once per <see cref="IsAvailable"/> transition; arg is the new value.</summary>
    event EventHandler<bool>? AvailabilityChanged;

    /// <summary>Connect / immediately disconnect to refresh <see cref="IsAvailable"/>.
    /// Waits for a request of this process that is in flight.</summary>
    Task<bool> CheckAvailabilityAsync(CancellationToken ct = default);

    /// <summary>
    /// Ask the app for a unique AOB at <paramref name="module"/> +
    /// <paramref name="address"/>. Provide <paramref name="processId"/> (or
    /// <paramref name="processName"/>) so the app attaches to the right game;
    /// when both are null the app falls back to CE's currently-attached process.
    /// </summary>
    Task<GenerateAobResult> GenerateAobAsync(string module, string address,
                                             uint? processId = null,
                                             string? processName = null,
                                             CancellationToken ct = default);
}

public sealed class AobMakerAppClient : IAobMakerAppClient, IDisposable
{
    private const string PipeName = "AOBMaker";

    /// <summary>Mode D scans the whole module at each expansion step, which takes
    /// seconds on a large GameAssembly.dll.</summary>
    private const int GenerateTimeoutMs = 30_000;

    private const string TypeGenerateAob = "GenerateAob";
    private const string RejectedPrefix  = "Rejected:";
    private const string NotCodePrefix   = "Not code:";

    private readonly FileLogger?  _logger;
    private readonly AobMakerPipe _pipe;
    private readonly int          _generateTimeoutMs;

    public bool IsAvailable => _pipe.IsAvailable;
    public event EventHandler<bool>? AvailabilityChanged;

    public AobMakerAppClient(FileLogger? logger = null) : this(logger, PipeName) { }

    /// <summary>Test seam, as on <see cref="AobMakerBridge"/>.</summary>
    internal AobMakerAppClient(FileLogger? logger, string pipeNameOverride,
                               int generateTimeoutMs = GenerateTimeoutMs,
                               int connectTimeoutMs = AobMakerPipe.DefaultConnectTimeoutMs,
                               Func<string, bool>? pipeExists = null)
    {
        _logger            = logger;
        _generateTimeoutMs = generateTimeoutMs;
        _pipe              = new AobMakerPipe(pipeNameOverride, connectTimeoutMs, pipeExists);
        _pipe.AvailabilityChanged += v => AvailabilityChanged?.Invoke(this, v);
    }

    // ---------- Public API ----------------------------------------------

    public async Task<bool> CheckAvailabilityAsync(CancellationToken ct = default)
    {
        AobMakerPipeFailure failure = await _pipe.ProbeAsync(ct).ConfigureAwait(false);
        Log($"AobMakerApp CheckAvailability: {(failure == AobMakerPipeFailure.None ? "ok" : failure.ToString())}");
        return failure is AobMakerPipeFailure.None or AobMakerPipeFailure.Busy;
    }

    public async Task<GenerateAobResult> GenerateAobAsync(string module, string address,
                                                          uint? processId = null,
                                                          string? processName = null,
                                                          CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(address))
            return GenerateAobResult.Fail(GenerateAobFailure.Failed, "address must not be empty");

        byte[] request = JsonSerializer.SerializeToUtf8Bytes(new AobMakerAppMessage
        {
            Type        = TypeGenerateAob,
            Module      = string.IsNullOrEmpty(module) ? null : module,
            Address     = address,
            ProcessId   = processId,
            ProcessName = string.IsNullOrEmpty(processName) ? null : processName,
        }, AobMakerAppJsonContext.Default.AobMakerAppMessage);

        AobMakerPipeReply raw = await _pipe.ExchangeAsync(request, _generateTimeoutMs, ct).ConfigureAwait(false);
        GenerateAobResult result = raw.Payload is null
            ? GenerateAobResult.Fail(raw.Failure switch
            {
                AobMakerPipeFailure.Absent       => GenerateAobFailure.NotRunning,
                AobMakerPipeFailure.Busy         => GenerateAobFailure.Busy,
                AobMakerPipeFailure.AccessDenied => GenerateAobFailure.Rejected,
                AobMakerPipeFailure.TimedOut     => GenerateAobFailure.TimedOut,
                AobMakerPipeFailure.Cancelled    => GenerateAobFailure.Cancelled,
                _                                => GenerateAobFailure.NoReply,
            }, raw.Detail)
            : Interpret(raw.Payload, module);

        Log($"AobMakerApp {TypeGenerateAob} → {module}!{address} pid={processId?.ToString() ?? "-"}: "
            + (result.Success
                ? $"ok (matchCount={result.MatchCount}, injectionOffset={result.InjectionOffset})"
                : $"{result.Failure} ({result.Message ?? "no message"})"));
        return result;
    }

    // ---------- Internals -----------------------------------------------

    /// <summary>Builds before v20260930 leave <c>success</c> out when it is false.</summary>
    private static GenerateAobResult Interpret(byte[] payload, string module)
    {
        AobMakerAppMessage? reply = null;
        try { reply = JsonSerializer.Deserialize(payload, AobMakerAppJsonContext.Default.AobMakerAppMessage); }
        catch (JsonException) { /* reported as no reply */ }
        if (reply is null) return GenerateAobResult.Fail(GenerateAobFailure.NoReply);

        if (!reply.Success || string.IsNullOrEmpty(reply.Aob))
        {
            string message = reply.Message ?? "it could not generate a unique AOB";
            return GenerateAobResult.Fail(
                message.StartsWith(RejectedPrefix, StringComparison.Ordinal) ? GenerateAobFailure.Rejected
                : message.StartsWith(NotCodePrefix, StringComparison.Ordinal) ? GenerateAobFailure.NotCode
                : GenerateAobFailure.Failed, message);
        }
        return new GenerateAobResult
        {
            Success         = true,
            Aob             = reply.Aob,
            InjectionOffset = reply.InjectionOffset,
            MatchCount      = reply.MatchCount,
            Module          = reply.Module ?? module,
            Message         = reply.Message,
        };
    }

    private void Log(string line) => _logger?.Write(Constants.LogCategoryView, line);

    public void Dispose() => _pipe.Dispose();
}

/// <summary>
/// Wire model for the GenerateAob request/response — every field optional
/// except <c>type</c>. The app ignores unknown extras, so one class serves
/// both directions.
/// </summary>
internal sealed class AobMakerAppMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;

    // ----- request -----
    [JsonPropertyName("module")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Module { get; set; }

    [JsonPropertyName("address")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Address { get; set; }

    [JsonPropertyName("processId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? ProcessId { get; set; }

    [JsonPropertyName("processName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProcessName { get; set; }

    // ----- response -----
    [JsonPropertyName("success")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Success { get; set; }

    [JsonPropertyName("aob")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Aob { get; set; }

    [JsonPropertyName("injectionOffset")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int InjectionOffset { get; set; }

    [JsonPropertyName("matchCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MatchCount { get; set; }

    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; set; }

    // pos / aoblen are only present for RIP-relative seeds (symbol-scan helpers).
    // Carried for completeness; not consumed by the AA-script generator yet.
    [JsonPropertyName("pos")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Pos { get; set; }

    [JsonPropertyName("aoblen")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AobLen { get; set; }
}

[JsonSerializable(typeof(AobMakerAppMessage))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy   = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class AobMakerAppJsonContext : JsonSerializerContext
{
}
