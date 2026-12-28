// AobMakerAppClient.cs — client for the AOBMaker *standalone app*.
//
// Distinct from AobMakerBridge (the AOBMaker *CE plugin* on
// \\.\pipe\AOBMakerCEBridge). The standalone app listens on \\.\pipe\AOBMaker.
// The commands this client uses:
//
//   GenerateAob — module + address → a UNIQUE AOB (Mode D). The app attaches
//                 to the target game (usermode ReadProcessMemory), seeds Iced
//                 on the requested instruction, and expands the pattern until
//                 it matches exactly once in the module. Takes a few seconds.
//
//   ImportCheatTableXml — a CE <CheatTable> → records in CE, which the app builds
//                 through its CE plugin. CeTableImport.cs has the outcomes.
//
// The app answers both only for the same Windows user at the same or a higher
// integrity level than its own; otherwise the reply's message starts with
// "Rejected:". The pipe itself is open to everyone, so a successful probe does
// not mean a request will be served.
//
// Transport and overlap rules: AobMakerPipe.cs.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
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

    /// <summary>Number of module hits for the pattern (<c>1</c> = unique); 0 when the
    /// reply does not say.</summary>
    public int     MatchCount { get; init; }

    /// <summary>The module the app scanned, as its reply names it; null when it does not.</summary>
    public string? Module { get; init; }

    /// <summary>Human-readable message / error reason.</summary>
    public string? Message { get; init; }

    public static GenerateAobResult Fail(GenerateAobFailure failure, string? message = null) =>
        new() { Success = false, Failure = failure, Message = message };

    /// <summary>True when the next address would fail the same way, so asking again
    /// for it only costs time.</summary>
    public bool FailureIsAboutTheApp =>
        Failure is not (GenerateAobFailure.None or GenerateAobFailure.NotCode or GenerateAobFailure.Failed);

    private const string WarningMarker = "Warning:";

    /// <summary>The app's doubt about its own pattern, which it adds to the message of a
    /// success: the code at the address changed or looks patched. Null when there is none.</summary>
    public string? Warning
    {
        get
        {
            int at = Success && Message is not null ? Message.IndexOf(WarningMarker, StringComparison.Ordinal) : -1;
            string text = at < 0 ? string.Empty : Message![(at + WarningMarker.Length)..].Trim();
            return text.Length == 0 ? null : text;
        }
    }

    /// <summary>True when the reply itself says the pattern occurs once, in
    /// <paramref name="methodModule"/>, and has no doubt about it.</summary>
    public bool IsUniqueIn(string methodModule) =>
        Success && !string.IsNullOrEmpty(Aob) && MatchCount == 1 && SameModule(Module, methodModule) && Warning is null;

    /// <summary>What a successful reply lacks for <see cref="IsUniqueIn"/>.</summary>
    public string DescribeNotUnique(string methodModule) =>
        string.IsNullOrEmpty(Module) ? "the AOBMaker app's reply does not name the module it scanned."
        : !SameModule(Module, methodModule) ? $"the AOBMaker app's pattern is for {Module}, and the method is in {methodModule}."
        : MatchCount == 0 ? $"the AOBMaker app's reply does not say how often its pattern occurs in {Module}."
        : MatchCount == 1 && Warning is { } doubt
            ? $"the AOBMaker app warns about its own pattern, which is not used: {doubt.TrimEnd('.')}."
        : $"the AOBMaker app's pattern occurs {MatchCount} times in {Module}.";

    private static bool SameModule(string? a, string b) =>
        !string.IsNullOrWhiteSpace(a)
        && string.Equals(Path.GetFileName(a.Trim()), Path.GetFileName(b.Trim()), StringComparison.OrdinalIgnoreCase);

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

    /// <summary>The app's build number, read from its program file; null when it is not
    /// running or cannot be told. Sends no request.</summary>
    Task<int?> GetBuildNumberAsync(CancellationToken ct = default);

    /// <summary>
    /// Have the app build a <c>&lt;CheatTable&gt;</c> in CE, at the root of the address
    /// list, unticked. Takes up to minutes; a cancelled or timed-out import may go on
    /// in the app, and nothing is rolled back.
    /// </summary>
    Task<CeTableImportResult> ImportCheatTableXmlAsync(string xml, string description,
                                                       CancellationToken ct = default);
}

/// <summary>What the app's replies say about its age. No reply carries a version.</summary>
public enum AobMakerAppBuild
{
    Unknown,
    /// <summary>Drops parts of an import without a word, and answers no unknown command.</summary>
    BeforeV20260930,
    V20260930OrLater,
}

public sealed class AobMakerAppClient : IAobMakerAppClient, IDisposable
{
    private const string PipeName = "AOBMaker";

    /// <summary>Mode D scans the whole module at each expansion step, which takes
    /// seconds on a large GameAssembly.dll.</summary>
    private const int GenerateTimeoutMs = 30_000;

    /// <summary>The app sends the table on in parts and gives CE a minute for each.</summary>
    private const int ImportTimeoutMs = 600_000;
    private const int ProbeTimeoutMs  = 2_000;

    private const string TypeGenerateAob = "GenerateAob";
    private const string TypeImport      = "ImportCheatTableXml";
    /// <summary>Not a command. The app answers it with an error from v20260930 on, and
    /// not at all before.</summary>
    private const string TypeAgeProbe    = "DiscreteBuildProbe";
    private const string TypeError       = "Error";
    internal const string RejectedPrefix = "Rejected:";
    private const string NotCodePrefix   = "Not code:";

    private readonly FileLogger?  _logger;
    private readonly AobMakerPipe _pipe;
    private readonly int          _generateTimeoutMs;
    private readonly int          _importTimeoutMs;
    private readonly int          _probeTimeoutMs;
    private readonly Func<uint, Version?> _fileVersionOf;
    private int                   _build;

    /// <summary>What the replies said so far; forgotten when the pipe goes away.</summary>
    public AobMakerAppBuild Build => (AobMakerAppBuild)Volatile.Read(ref _build);

    /// <summary>Fires when <see cref="Build"/> changes; the argument is the new value.</summary>
    public event EventHandler<AobMakerAppBuild>? BuildChanged;

    public bool IsAvailable => _pipe.IsAvailable;
    public event EventHandler<bool>? AvailabilityChanged;

    /// <param name="fileVersionOf">The file version of a process's program; null when unknown.</param>
    public AobMakerAppClient(FileLogger? logger = null, Func<uint, Version?>? fileVersionOf = null)
        : this(logger, PipeName, fileVersionOf: fileVersionOf) { }

    /// <summary>Test seam, as on <see cref="AobMakerBridge"/>.</summary>
    internal AobMakerAppClient(FileLogger? logger, string pipeNameOverride,
                               int generateTimeoutMs = GenerateTimeoutMs,
                               int connectTimeoutMs = AobMakerPipe.DefaultConnectTimeoutMs,
                               Func<string, bool>? pipeExists = null,
                               int importTimeoutMs = ImportTimeoutMs,
                               int probeTimeoutMs = ProbeTimeoutMs,
                               Func<uint, Version?>? fileVersionOf = null)
    {
        _fileVersionOf     = fileVersionOf ?? (_ => null);
        _logger            = logger;
        _generateTimeoutMs = generateTimeoutMs;
        _importTimeoutMs   = importTimeoutMs;
        _probeTimeoutMs    = probeTimeoutMs;
        _pipe              = new AobMakerPipe(pipeNameOverride, connectTimeoutMs, pipeExists);
        _pipe.AvailabilityChanged += v =>
        {
            if (!v) NoteBuild(AobMakerAppBuild.Unknown);
            AvailabilityChanged?.Invoke(this, v);
        };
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

        byte[] request = Encode(new AobMakerAppMessage
        {
            Type        = TypeGenerateAob,
            Module      = string.IsNullOrEmpty(module) ? null : module,
            Address     = address,
            ProcessId   = processId,
            ProcessName = string.IsNullOrEmpty(processName) ? null : processName,
        });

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
            : Interpret(raw.Payload);

        Log($"AobMakerApp {TypeGenerateAob} → {module}!{address} pid={processId?.ToString() ?? "-"}: "
            + (result.Success
                ? $"ok (matchCount={result.MatchCount}, injectionOffset={result.InjectionOffset})"
                : $"{result.Failure} ({result.Message ?? "no message"})"));
        return result;
    }

    /// <inheritdoc/>
    /// <remarks>AOBMaker stamps its files year.month.day.build.</remarks>
    public async Task<int?> GetBuildNumberAsync(CancellationToken ct = default)
    {
        using AobMakerPipe.Lease? lease = await _pipe.EnterAsync(ct).ConfigureAwait(false);
        if (lease is null) return null;
        // The connect alone waits its whole deadline for a pipe that is not there.
        if (!_pipe.IsAvailable && !await Task.Run(() => _pipe.Exists, CancellationToken.None).ConfigureAwait(false))
            return null;
        Version? version = await lease.ServerProcessIdAsync(ct).ConfigureAwait(false) is { } pid
            ? await Task.Run(() => _fileVersionOf(pid), CancellationToken.None).ConfigureAwait(false) : null;
        Log($"AobMakerApp file version: {version?.ToString() ?? "unknown"}");
        return version is { Major: >= 2026, Revision: > 0 } ? version.Revision : null;
    }

    /// <inheritdoc/>
    /// <remarks>An app before v20260930 would import the table without parts of it and
    /// say nothing, so its age is asked first, until it is known to be new enough.</remarks>
    public async Task<CeTableImportResult> ImportCheatTableXmlAsync(string xml, string description,
                                                                    CancellationToken ct = default)
    {
        byte[] request = await Task.Run(() => Encode(new AobMakerAppMessage
        {
            Type        = TypeImport,
            Description = description,
            Xml         = xml,
        }), CancellationToken.None).ConfigureAwait(false);

        CeTableImportResult result = await SendImportAsync(request, ct).ConfigureAwait(false);
        Log($"AobMakerApp {TypeImport} → '{description}' ({xml.Length:N0} chars): {result.Failure}"
            + $" created={result.Created?.ToString() ?? "-"} nothingCreated={result.NothingCreated}"
            + (string.IsNullOrEmpty(result.Message) ? string.Empty : $" ({result.Message})"));
        return result;
    }

    private async Task<CeTableImportResult> SendImportAsync(byte[] request, CancellationToken ct)
    {
        using AobMakerPipe.Lease? lease = await _pipe.EnterAsync(ct).ConfigureAwait(false);
        if (lease is null) return CeTableImportResult.Nothing(CeTableImportFailure.Cancelled);
        if (request.Length > AobMakerPipe.MaxMessageSize)
            return CeTableImportResult.Nothing(CeTableImportFailure.TooLarge,
                $"{request.Length:N0} bytes, and AOBMaker takes at most {AobMakerPipe.MaxMessageSize:N0}");

        if (Build != AobMakerAppBuild.V20260930OrLater)
        {
            AobMakerPipeReply probe = await lease.ExchangeAsync(
                Encode(new AobMakerAppMessage { Type = TypeAgeProbe }), _probeTimeoutMs, ct).ConfigureAwait(false);
            switch (probe.Failure)
            {
                case AobMakerPipeFailure.None:
                    NoteBuild(AobMakerAppBuild.V20260930OrLater);
                    break;
                case AobMakerPipeFailure.NoReply or AobMakerPipeFailure.TimedOut when probe.Delivered:
                    NoteBuild(AobMakerAppBuild.BeforeV20260930);
                    break;
                default:
                    return CeTableImportResult.Nothing(Map(probe.Failure), probe.Detail);
            }
        }
        if (Build == AobMakerAppBuild.BeforeV20260930)
            return CeTableImportResult.Nothing(CeTableImportFailure.TooOld);

        AobMakerPipeReply raw = await lease.ExchangeAsync(request, _importTimeoutMs, ct).ConfigureAwait(false);
        if (raw.Payload is null)
            return new CeTableImportResult { Failure = Map(raw.Failure), Message = raw.Detail, NothingCreated = !raw.Delivered };

        AobMakerAppMessage? reply = Parse(raw.Payload);
        if (reply is null) return new CeTableImportResult { Failure = CeTableImportFailure.NoReply };
        if (reply.Success == true)
        {
            return new CeTableImportResult
            {
                Created = reply.TotalCreated,
                Message = reply.Message,
                Dropped = reply.Dropped?.Select(d => new CeTableDropped(d.Element, d.RecordCount, d.FirstDescription)).ToList(),
            };
        }
        string message = reply.Message ?? "it gave no reason";
        return new CeTableImportResult
        {
            Failure = message.StartsWith(RejectedPrefix, StringComparison.Ordinal)
                ? CeTableImportFailure.Rejected : CeTableImportFailure.Failed,
            Message        = message,
            Created        = reply.TotalCreated,
            NothingCreated = reply.Type == TypeError || CeTableImportResult.SaysNothingCreated(reply.TotalCreated, message),
        };
    }

    // ---------- Internals -----------------------------------------------

    private static CeTableImportFailure Map(AobMakerPipeFailure failure) => failure switch
    {
        AobMakerPipeFailure.Absent       => CeTableImportFailure.NotRunning,
        AobMakerPipeFailure.Busy         => CeTableImportFailure.Busy,
        AobMakerPipeFailure.AccessDenied => CeTableImportFailure.Rejected,
        AobMakerPipeFailure.TooLarge     => CeTableImportFailure.TooLarge,
        AobMakerPipeFailure.TimedOut     => CeTableImportFailure.TimedOut,
        AobMakerPipeFailure.Cancelled    => CeTableImportFailure.Cancelled,
        _                                => CeTableImportFailure.NoReply,
    };

    private void NoteBuild(AobMakerAppBuild build)
    {
        if (Interlocked.Exchange(ref _build, (int)build) == (int)build) return;
        Log($"AobMakerApp build: {build}");
        BuildChanged?.Invoke(this, build);
    }

    /// <summary>Relaxed escaping: the default one writes each angle bracket of a table
    /// as six bytes, and the request has a size limit.</summary>
    internal static byte[] Encode(AobMakerAppMessage message) =>
        JsonSerializer.SerializeToUtf8Bytes(message, AobMakerAppJsonContext.Relaxed.AobMakerAppMessage);

    private static AobMakerAppMessage? Parse(byte[] payload)
    {
        try { return JsonSerializer.Deserialize(payload, AobMakerAppJsonContext.Default.AobMakerAppMessage); }
        catch (JsonException) { return null; }
    }

    /// <summary>Builds before v20260930 leave <c>success</c> out when it is false.</summary>
    private GenerateAobResult Interpret(byte[] payload)
    {
        AobMakerAppMessage? reply = Parse(payload);
        if (reply is null) return GenerateAobResult.Fail(GenerateAobFailure.NoReply);
        if (reply.Success is null)
            NoteBuild(AobMakerAppBuild.BeforeV20260930);
        else if (reply.Success == false)
            NoteBuild(AobMakerAppBuild.V20260930OrLater);

        if (reply.Success != true || string.IsNullOrEmpty(reply.Aob))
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
            Module          = reply.Module,
            Message         = reply.Message,
        };
    }

    private void Log(string line) => _logger?.Write(Constants.LogCategoryView, line);

    public void Dispose() => _pipe.Dispose();
}

/// <summary>
/// Wire model for the app's requests and replies — every field optional
/// except <c>type</c>. Both sides ignore unknown extras, so one class serves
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

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("xml")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Xml { get; set; }

    // ----- response -----
    [JsonPropertyName("success")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Success { get; set; }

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

    [JsonPropertyName("totalCreated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TotalCreated { get; set; }

    [JsonPropertyName("dropped")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AobMakerDroppedWire>? Dropped { get; set; }
}

/// <summary>One element of an import reply's <c>dropped[]</c>.</summary>
internal sealed class AobMakerDroppedWire
{
    [JsonPropertyName("element")]          public string  Element          { get; set; } = string.Empty;
    [JsonPropertyName("recordCount")]      public int     RecordCount      { get; set; }
    [JsonPropertyName("firstDescription")] public string? FirstDescription { get; set; }
}

[JsonSerializable(typeof(AobMakerAppMessage))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy   = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class AobMakerAppJsonContext : JsonSerializerContext
{
    private static AobMakerAppJsonContext? _relaxed;
    public static AobMakerAppJsonContext Relaxed => _relaxed ??= new(new JsonSerializerOptions
    {
        Encoder                = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });
}
