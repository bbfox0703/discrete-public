// AobMakerBridge.cs — client for AOBMaker's CE plugin.
//
// AOBMaker ships a Cheat Engine plugin that listens on
// \\.\pipe\AOBMakerCEBridge and forwards JSON requests into CE's runtime.
// Transport and overlap rules: AobMakerPipe.cs. Outcomes and user-facing
// sentences: AobMakerResult.cs. Contract: docs/ce-bridge-integration.md.
//
// A request that got no reply is never sent again: the plugin may have carried
// it out, and a second send would leave two records in the user's table.
//
// Native AOT: System.IO.Pipes is AOT-safe, and serialization goes through the
// [JsonSerializable] source-gen context below.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services;

/// <summary>
/// Cheat Engine memory-record value types in CE's internal TVariableType
/// numbering (NOT SDK header order). Used by
/// <see cref="IAobMakerBridge.CreateMemoryRecordAsync"/> and the
/// <c>records[]</c> element type in
/// <see cref="IAobMakerBridge.CreateAAScriptWithRecordsAsync"/>.
/// </summary>
public enum CeValueType
{
    Byte           = 0,
    Word           = 1,
    Dword          = 2,
    Qword          = 3,
    Single         = 4,
    Double         = 5,
    String         = 6,
    UnicodeString  = 7,
    ByteArray      = 8,
    Binary         = 9,
}

/// <summary>
/// One child memory record under a parent AA script (the
/// <c>records[]</c> element of
/// <see cref="IAobMakerBridge.CreateAAScriptWithRecordsAsync"/>).
/// Mirrors the C++ <c>RecordDef</c> in
/// <c>AOBMaker/plugins/CEPlugin/src/pipe_server.cpp</c>.
/// </summary>
public sealed class AaScriptChildRecord
{
    /// <summary>Description shown in CE's address list (column 1).</summary>
    public required string Description { get; init; }

    /// <summary>
    /// Base address — typically a registered symbol name (e.g.
    /// "PlayerBase") or a hex literal. CE resolves this each refresh.
    /// </summary>
    public required string Address { get; init; }

    /// <summary>CE TVariableType value.</summary>
    public required CeValueType ValueType { get; init; }

    /// <summary>True for signed integer rendering (ignored on float / string types).</summary>
    public bool IsSigned { get; init; }

    /// <summary>
    /// Pointer-chain offsets in bytes, in Cheat Engine <c>.CT</c> /
    /// <c>MemoryRecord.Offset[0..n-1]</c> order: <c>Offsets[0]</c> is
    /// assigned to <c>child.Offset[0]</c> (applied LAST, closest to the
    /// target value) and <c>Offsets[n-1]</c> is applied FIRST right after
    /// dereferencing <see cref="Address"/>. Empty / null → no pointer walk.
    /// </summary>
    public IReadOnlyList<int>? Offsets { get; init; }

    /// <summary>
    /// CE <c>TColor</c> as at most 6 hex digits in BGR order, without a "#" or
    /// "0x" ("0000FF" is red). Null → CE default.
    /// </summary>
    public string? Color { get; init; }

    /// <summary>
    /// Length in CHARACTERS of a UTF-16 string record. The
    /// <c>CreateAAScriptWithRecords</c> command has no field for it, so a record
    /// that sets it goes through the record tree.
    /// </summary>
    public int? StringLength { get; init; }

    /// <summary>
    /// Length of an Array of byte record. <c>CreateAAScriptWithRecords</c> has no field
    /// for it and builds <see cref="ValueType"/>, which then is the widest scalar inside
    /// the value.
    /// </summary>
    public int? ByteLength { get; init; }
}

/// <summary>
/// One record of <see cref="IAobMakerBridge.CreateRecordTreeAsync"/>: either an
/// Auto Assembler script (<see cref="Script"/> set) or a value record.
/// </summary>
public sealed record CeRecordNode
{
    public required string Description { get; init; }

    /// <summary>Address expression of a value record; empty on a script.</summary>
    public string Address { get; init; } = string.Empty;

    /// <summary>Index of the parent in the same list; it must come earlier. Null = root.</summary>
    public int? Parent { get; init; }

    public string? Script { get; init; }

    /// <summary>CE value type keyword ("String", "4 Bytes", …); ignored on a script.</summary>
    public string? Type { get; init; }

    /// <summary>Pointer chain, same order as <see cref="AaScriptChildRecord.Offsets"/>.</summary>
    public IReadOnlyList<int>? Offsets { get; init; }

    /// <summary>String length in characters.</summary>
    public int? Length { get; init; }

    /// <summary>Length of an "Array of byte". A plugin that cannot set it would build a
    /// record of length 0, so such a plugin is sent <see cref="ScalarType"/> instead.</summary>
    public int? ByteLength { get; init; }

    /// <summary>The scalar to send where <see cref="ByteLength"/> cannot be.</summary>
    public string? ScalarType { get; init; }

    public bool Unicode   { get; init; }
    public bool IsSigned  { get; init; }

    /// <summary>Hide the children, and deactivate them with the record.</summary>
    public bool Collapsed { get; init; }

    /// <summary>A plain folder: no address, no value.</summary>
    public bool Group { get; init; }

    /// <summary>Drop-down list, one <c>value:text</c> per line.</summary>
    public string? DropDown { get; init; }

    /// <summary>CE takes only a listed value from the user.</summary>
    public bool DropDownReadOnly { get; init; }

    /// <summary>Goes behind the description where the plugin cannot build
    /// <see cref="DropDown"/>: what the user has to know without it.</summary>
    public string? NoteWithoutDropDown { get; init; }
}

/// <summary>The process Cheat Engine has open; <see cref="ProcessId"/> 0 = none.</summary>
/// <param name="ProcessName">For display only: the plugin reads it through the ANSI
/// API, so a name outside the code page arrives garbled.</param>
public readonly record struct CeAttachedProcess(uint ProcessId, string ProcessName);

/// <summary>What the plugin's replies say about its age. A plugin before
/// <see cref="AobMakerResult.DropDownVersion"/> has no command that names its build;
/// what a newer one can do is asked by feature name.</summary>
public enum AobMakerPluginBuild
{
    Unknown,
    /// <summary>No record tree and no folder placement.</summary>
    BeforeV20260813,
    /// <summary>No activation result, and a folder name matches at any depth.</summary>
    BeforeV20260930,
    V20260930OrLater,
}

/// <summary>
/// Bridge to AOBMaker's CE plugin. No method throws on a connect / IO / timeout
/// failure: the outcome says what happened, so the rest of the UI keeps working
/// when CE or AOBMaker is not there.
/// </summary>
public interface IAobMakerBridge
{
    /// <summary>
    /// Cached availability from the most recent pipe operation. A busy plugin is
    /// available.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Fires when <see cref="IsAvailable"/> transitions (true→false or
    /// false→true), once per transition. The bool argument is the new
    /// value.
    /// </summary>
    event EventHandler<bool>? AvailabilityChanged;

    /// <summary>
    /// Connect / immediately disconnect to update <see cref="IsAvailable"/>.
    /// Waits for a request of this process that is in flight.
    /// </summary>
    Task<bool> CheckAvailabilityAsync(CancellationToken ct = default);

    /// <summary>
    /// The CE folder new scripts go into, with their child records; null or empty =
    /// the root of the address list. The plugin reuses a group header of that name at
    /// the root, or makes one; a plugin before
    /// <see cref="AobMakerResult.GroupAtRootVersion"/> takes the first such record at
    /// any depth, so the name has to be one nobody else uses. A record tree goes there
    /// too with a plugin of <see cref="AobMakerResult.DropDownVersion"/> or later, and to
    /// the root with an older one; <see cref="AobMakerResult.Folder"/> says which.
    /// </summary>
    string? PushFolder { get; set; }

    /// <summary>Which process CE has open. Null when the plugin cannot say: not
    /// there, busy, too slow, or it does not know the command.</summary>
    Task<CeAttachedProcess?> GetAttachedProcessAsync(CancellationToken ct = default);

    /// <summary>The names of what the plugin can do. Empty for a plugin too old to be
    /// asked; null when it did not answer.</summary>
    Task<IReadOnlyList<string>?> GetFeaturesAsync(CancellationToken ct = default);

    /// <summary>
    /// Run <paramref name="work"/> while no request of this bridge uses the plugin's
    /// pipe. The plugin serves one client at a time, so a program that drives it on
    /// our behalf needs it to itself. <paramref name="work"/> must not call the bridge.
    /// </summary>
    /// <exception cref="OperationCanceledException">Cancelled before the pipe was free.</exception>
    Task<T> RunExclusiveAsync<T>(Func<Task<T>> work, CancellationToken ct = default);

    /// <summary>
    /// Open / move CE's Memory View hex pane to <paramref name="hexAddress"/>.
    /// Pass the address as bare hex (no <c>0x</c> prefix); the bridge
    /// trims a leading <c>0x</c> defensively.
    /// </summary>
    Task<AobMakerResult> NavigateHexViewAsync(string hexAddress, CancellationToken ct = default);

    /// <summary>Open / move CE's Disassembler pane to the given address.</summary>
    Task<AobMakerResult> NavigateDisassemblerAsync(string hexAddress, CancellationToken ct = default);

    /// <summary>
    /// Push a complete AA script (ENABLE/DISABLE pair) into
    /// CE's address list as a new memory record of type vtAutoAssembler.
    /// </summary>
    /// <param name="description">CE entry description (column 1 of the address list).</param>
    /// <param name="script">Full AA script text — both <c>[ENABLE]</c> and <c>[DISABLE]</c> blocks.</param>
    /// <param name="autoActivate">When true, CE runs the script before it replies; the
    /// result's <see cref="AobMakerResult.Activated"/> says whether it worked.</param>
    /// <param name="atRoot">When true, <see cref="PushFolder"/> does not apply.</param>
    Task<AobMakerResult> CreateAAScriptAsync(string description, string script,
                                             bool autoActivate = false,
                                             bool atRoot = false,
                                             CancellationToken ct = default);

    /// <summary>
    /// Push a primitive memory record into CE's address list. The command carries
    /// no string length, so a string record shows nothing: use
    /// <see cref="CreateRecordTreeAsync"/> for one.
    /// </summary>
    /// <param name="description">CE entry description.</param>
    /// <param name="address">Address as hex literal or registered symbol name.</param>
    /// <param name="valueType">CE TVariableType.</param>
    /// <param name="isSigned">Signed integer rendering toggle (ignored on non-int types).</param>
    Task<AobMakerResult> CreateMemoryRecordAsync(string description, string address,
                                                 CeValueType valueType, bool isSigned = false,
                                                 CancellationToken ct = default);

    /// <summary>
    /// Push one parent AA script with N pointer-chain child memory records under it.
    /// Same string limit as <see cref="CreateMemoryRecordAsync"/>.
    /// </summary>
    /// <param name="description">Parent AA script description.</param>
    /// <param name="script">Full parent AA script text (ENABLE/DISABLE).</param>
    /// <param name="records">Child records to append under the parent.</param>
    /// <param name="autoActivate">When true, CE runs the parent before it replies.</param>
    /// <param name="hideChildren">When true, parent gets <c>[moHideChildren,moDeactivateChildrenAsWell]</c> options — child records collapse under the parent in CE's tree.</param>
    Task<AobMakerResult> CreateAAScriptWithRecordsAsync(string description, string script,
                                                        IReadOnlyList<AaScriptChildRecord> records,
                                                        bool autoActivate = false,
                                                        bool hideChildren = true,
                                                        CancellationToken ct = default);

    /// <summary>
    /// Build a tree of records, strings with a length among them. Needs a plugin of
    /// <see cref="AobMakerResult.RecordTreeMinimumVersion"/> or later;
    /// <see cref="AobMakerOutcome.NotSupported"/> from an older one, with nothing
    /// created. A tree CE built only in part is
    /// <see cref="AobMakerOutcome.Refused"/> and stays in CE.
    /// </summary>
    Task<AobMakerResult> CreateRecordTreeAsync(string description, IReadOnlyList<CeRecordNode> nodes,
                                               CancellationToken ct = default);

    /// <summary>
    /// Embed a UTF-8 file into the currently-open CE table's
    /// <c>&lt;Files&gt;</c> section, replacing one of the same name.
    /// </summary>
    /// <param name="fileName">Filename inside the .CT (case-sensitive — used by <c>findTableFile</c> from AA scripts).</param>
    /// <param name="content">Raw UTF-8 file content.</param>
    Task<AobMakerResult> InjectTableFileAsync(string fileName, string content,
                                              CancellationToken ct = default);
}

public sealed class AobMakerBridge : IAobMakerBridge, IDisposable
{
    private const string PipeName = "AOBMakerCEBridge";

    /// <summary>In <see cref="GetFeaturesAsync"/>: records can have a drop-down list.</summary>
    public const string FeatureDropDown = "bulk.dropDown";

    internal const string FeatureScriptVerbatim = "bulk.scriptVerbatim";
    internal const string FeatureByteLength     = "bulk.byteLength";
    internal const string FeatureParentId       = "bulk.parentId";
    internal const string FeaturePlainGroup     = "bulk.plainGroupHeader";

    private const string TypeNavigateHexView           = "NavigateHexView";
    private const string TypeNavigateDisassembler      = "NavigateDisassembler";
    private const string TypeCreateAAScript            = "CreateAAScript";
    private const string TypeCreateMemoryRecord        = "CreateMemoryRecord";
    private const string TypeCreateAAScriptWithRecords = "CreateAAScriptWithRecords";
    private const string TypeCreateRecordTreeBegin     = "CreateRecordTreeBegin";
    private const string TypeCreateRecordTreeChunk     = "CreateRecordTreeChunk";
    private const string TypeCreateRecordTreeEnd       = "CreateRecordTreeEnd";
    private const string TypeInjectTableFile           = "InjectTableFile";
    private const string TypeGetAttachedProcess        = "GetAttachedProcess";
    private const string TypeGetCapabilities           = "GetCapabilities";
    private const string TypeFindRecords               = "FindRecords";
    private const string TypeError                     = "Error";
    private const string UnknownTypeMessage            = "Unknown type";

    /// <summary>AOBMaker's own way to tell its plugin builds apart: the space before
    /// the bracket is the point. A record of this id is read if there is one, and
    /// nothing is changed.</summary>
    private const string BuildProbe = "{\"type\":\"GetRecordValues\",\"ids\": [2147483000]}";

    /// <summary>Reply deadlines in milliseconds. Every request runs on CE's main thread.</summary>
    internal sealed record Timeouts
    {
        /// <summary>Navigation and record-tree bookkeeping.</summary>
        public int Short    { get; init; } = 5_000;
        /// <summary>A create that runs no script, and a table-file embed.</summary>
        public int Create   { get; init; } = 15_000;
        /// <summary>A create that enables the script: CE runs the whole script (an AOB
        /// scan, a Mono attach) before it replies.</summary>
        public int Activate { get; init; } = 60_000;
        /// <summary>A question asked before every push; the plugin answers it without
        /// CE's main thread.</summary>
        public int Attach   { get; init; } = 1_500;
    }

    private readonly FileLogger?  _logger;
    private readonly AobMakerPipe _pipe;
    private readonly Timeouts     _timeouts;
    private int                   _build;

    public bool IsAvailable => _pipe.IsAvailable;
    public event EventHandler<bool>? AvailabilityChanged;
    public string? PushFolder { get; set; }

    /// <summary>What the replies said so far. Forgotten when the pipe goes away: the
    /// next CE may have another plugin.</summary>
    public AobMakerPluginBuild PluginBuild => (AobMakerPluginBuild)Volatile.Read(ref _build);

    /// <summary>Fires when <see cref="PluginBuild"/> changes; the argument is the new value.</summary>
    public event EventHandler<AobMakerPluginBuild>? PluginBuildChanged;

    public AobMakerBridge(FileLogger? logger = null) : this(logger, PipeName) { }

    /// <summary>Test seam: the pipe to reach, the deadlines, and how to tell a busy
    /// pipe from an absent one.</summary>
    internal AobMakerBridge(FileLogger? logger, string pipeNameOverride,
                            Timeouts? timeouts = null,
                            int connectTimeoutMs = AobMakerPipe.DefaultConnectTimeoutMs,
                            Func<string, bool>? pipeExists = null)
    {
        _logger   = logger;
        _timeouts = timeouts ?? new Timeouts();
        _pipe     = new AobMakerPipe(pipeNameOverride, connectTimeoutMs, pipeExists);
        _pipe.AvailabilityChanged += v =>
        {
            if (!v) NoteBuild(AobMakerPluginBuild.Unknown);
            AvailabilityChanged?.Invoke(this, v);
        };
    }

    // ---------- Public API ----------------------------------------------

    public async Task<bool> CheckAvailabilityAsync(CancellationToken ct = default)
    {
        AobMakerPipeFailure failure = await _pipe.ProbeAsync(ct).ConfigureAwait(false);
        Log($"AobMaker CheckAvailability: {(failure == AobMakerPipeFailure.None ? "ok" : failure.ToString())}");
        return failure is AobMakerPipeFailure.None or AobMakerPipeFailure.Busy;
    }

    public Task<AobMakerResult> NavigateHexViewAsync(string hexAddress, CancellationToken ct = default)
        => NavigateAsync(TypeNavigateHexView, StripHexPrefix(hexAddress), ct);

    public Task<AobMakerResult> NavigateDisassemblerAsync(string hexAddress, CancellationToken ct = default)
        => NavigateAsync(TypeNavigateDisassembler, StripHexPrefix(hexAddress), ct);

    /// <summary>Ask what <see cref="PluginBuild"/> is, unless it is known to be new enough.</summary>
    public async Task<AobMakerPluginBuild> DetectBuildAsync(CancellationToken ct = default)
    {
        using AobMakerPipe.Lease? lease = await _pipe.EnterAsync(ct).ConfigureAwait(false);
        if (lease is null || PluginBuild == AobMakerPluginBuild.V20260930OrLater) return PluginBuild;
        var (reply, result) = await RoundTripAsync(lease, Encoding.UTF8.GetBytes(BuildProbe),
            _timeouts.Short, changesTable: false, "build probe", ct).ConfigureAwait(false);
        if (result.Outcome == AobMakerOutcome.NotSupported)
            NoteBuild(AobMakerPluginBuild.BeforeV20260813);
        else if (result.Ok && reply!.Statuses is { } statuses)
            NoteBuild(statuses.Count > 0 ? AobMakerPluginBuild.V20260930OrLater : AobMakerPluginBuild.BeforeV20260930);
        return PluginBuild;
    }

    public async Task<CeAttachedProcess?> GetAttachedProcessAsync(CancellationToken ct = default)
    {
        using AobMakerPipe.Lease? lease = await _pipe.EnterAsync(ct).ConfigureAwait(false);
        if (lease is null) return null;
        // The connect alone waits its whole deadline for a pipe that is not there.
        if (!_pipe.IsAvailable && !await Task.Run(() => _pipe.Exists, CancellationToken.None).ConfigureAwait(false))
            return null;
        var (reply, result) = await RoundTripAsync(lease, new AobMakerMessage { Type = TypeGetAttachedProcess },
            _timeouts.Attach, changesTable: false, TypeGetAttachedProcess, ct).ConfigureAwait(false);
        return result.Ok && reply!.ProcessId is { } pid
            ? new CeAttachedProcess(unchecked((uint)pid), reply.ProcessName ?? string.Empty)
            : null;
    }

    public async Task<IReadOnlyList<string>?> GetFeaturesAsync(CancellationToken ct = default)
    {
        using AobMakerPipe.Lease? lease = await _pipe.EnterAsync(ct).ConfigureAwait(false);
        if (lease is null) return null;
        // The connect alone waits its whole deadline for a pipe that is not there.
        if (!_pipe.IsAvailable && !await Task.Run(() => _pipe.Exists, CancellationToken.None).ConfigureAwait(false))
            return null;
        return await AskFeaturesAsync(lease, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<string>?> AskFeaturesAsync(AobMakerPipe.Lease lease, CancellationToken ct)
    {
        var (reply, result) = await RoundTripAsync(lease, new AobMakerMessage { Type = TypeGetCapabilities },
            _timeouts.Attach, changesTable: false, TypeGetCapabilities, ct).ConfigureAwait(false);
        if (result.Outcome == AobMakerOutcome.NotSupported) return Array.Empty<string>();
        return result.Ok ? reply!.Features ?? new List<string>() : null;
    }

    public async Task<T> RunExclusiveAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
    {
        using AobMakerPipe.Lease? lease = await _pipe.EnterAsync(ct).ConfigureAwait(false);
        return lease is null ? throw new OperationCanceledException(ct) : await work().ConfigureAwait(false);
    }

    public Task<AobMakerResult> CreateAAScriptAsync(string description, string script,
                                                    bool autoActivate = false,
                                                    bool atRoot = false,
                                                    CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(script)) return NotSent(TypeCreateAAScript, "the script is empty");
        return SendAsync(new AobMakerMessage
        {
            Type         = TypeCreateAAScript,
            Description  = description,
            Group        = atRoot ? null : FolderOrNull(),
            Script       = script,
            AutoActivate = autoActivate,
        }, autoActivate ? _timeouts.Activate : _timeouts.Create, changesTable: true,
           $"{TypeCreateAAScript} → '{description}' (scriptLen={script.Length}, autoActivate={autoActivate})", ct);
    }

    public Task<AobMakerResult> CreateMemoryRecordAsync(string description, string address,
                                                        CeValueType valueType, bool isSigned = false,
                                                        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(address)) return NotSent(TypeCreateMemoryRecord, "the address is empty");
        return SendAsync(new AobMakerMessage
        {
            Type        = TypeCreateMemoryRecord,
            Description = description,
            Address     = address,
            ValueType   = (int)valueType,
            IsSigned    = isSigned,
        }, _timeouts.Create, changesTable: true,
           $"{TypeCreateMemoryRecord} → '{description}' @ {address} type={valueType} signed={isSigned}", ct);
    }

    public Task<AobMakerResult> CreateAAScriptWithRecordsAsync(string description, string script,
                                                               IReadOnlyList<AaScriptChildRecord> records,
                                                               bool autoActivate = false,
                                                               bool hideChildren = true,
                                                               CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(script)) return NotSent(TypeCreateAAScriptWithRecords, "the script is empty");
        return SendAsync(new AobMakerMessage
        {
            Type         = TypeCreateAAScriptWithRecords,
            Description  = description,
            Group        = FolderOrNull(),
            Script       = script,
            AutoActivate = autoActivate,
            HideChildren = hideChildren,
            Records      = MapRecords(records),
        }, autoActivate ? _timeouts.Activate : _timeouts.Create, changesTable: true,
           $"{TypeCreateAAScriptWithRecords} → '{description}' (scriptLen={script.Length}, records={records?.Count ?? 0})", ct);
    }

    public Task<AobMakerResult> InjectTableFileAsync(string fileName, string content,
                                                     CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(fileName))
            throw new ArgumentException("fileName must not be empty", nameof(fileName));
        if (string.IsNullOrEmpty(content))
            throw new ArgumentException("content must not be empty", nameof(content));
        return SendAsync(new AobMakerMessage
        {
            Type     = TypeInjectTableFile,
            FileName = fileName,
            Content  = content,
        }, _timeouts.Create, changesTable: true,
           $"{TypeInjectTableFile} → '{fileName}' ({content.Length:N0} chars)", ct);
    }

    /// <inheritdoc/>
    /// <remarks>All connections under one lease, the search for the folder included: two
    /// pushes would otherwise both find none and make two. The End request goes out once on
    /// every path after a successful Begin, cancellation included: it is what frees the
    /// batch in CE. Nothing is retried, because the plugin does not roll records back.</remarks>
    public async Task<AobMakerResult> CreateRecordTreeAsync(string description, IReadOnlyList<CeRecordNode> nodes,
                                                            CancellationToken ct = default)
    {
        string tag = $"CreateRecordTree → '{description}' ({nodes.Count} node(s))";
        if (nodes.Count == 0) return await NotSent(tag, "there are no records").ConfigureAwait(false);

        using AobMakerPipe.Lease? lease = await _pipe.EnterAsync(ct).ConfigureAwait(false);
        if (lease is null) return new AobMakerResult(AobMakerOutcome.Cancelled);

        string? folder = FolderOrNull();
        int? parentId = null;
        bool tooOld = false;
        if (folder is not null)
        {
            (parentId, bool make, tooOld) = await FindFolderAsync(lease, folder, ct).ConfigureAwait(false);
            if (make) nodes = InNewFolder(folder, nodes);
            else if (parentId is null) folder = null;
        }

        Task<(AobMakerMessage? Reply, AobMakerResult Result)> BeginAsync() => RoundTripAsync(lease, new AobMakerMessage
        {
            Type              = TypeCreateRecordTreeBegin,
            Description       = description,
            TotalNodes        = nodes.Count,
            Schema            = 1,
            ParentId          = parentId,
            ParentDescription = parentId is null ? null : folder,
        }, _timeouts.Short, changesTable: false, tag + " begin", ct);

        var (begin, beginResult) = await BeginAsync().ConfigureAwait(false);
        if (parentId is not null && beginResult.Outcome == AobMakerOutcome.Refused)
        {
            // The folder is gone or was renamed; a refused Begin created nothing.
            parentId = null;
            folder   = null;
            (begin, beginResult) = await BeginAsync().ConfigureAwait(false);
        }
        if (beginResult.Outcome == AobMakerOutcome.NotSupported) NoteBuild(AobMakerPluginBuild.BeforeV20260813);
        if (!beginResult.Ok) return beginResult;
        if (string.IsNullOrEmpty(begin!.BatchId))
            return new AobMakerResult(AobMakerOutcome.Refused, "the plugin gave no batch id");

        bool verbatim    = begin.Features?.Contains(FeatureScriptVerbatim) == true;
        NoteBuild(verbatim ? AobMakerPluginBuild.V20260930OrLater : AobMakerPluginBuild.BeforeV20260930);
        bool byteLengths = begin.Features?.Contains(FeatureByteLength) == true;
        bool dropDowns   = begin.Features?.Contains(FeatureDropDown) == true;
        // A plugin that does not list the feature ignored the parent.
        if (parentId is not null && begin.Features?.Contains(FeatureParentId) != true)
            (folder, tooOld) = (null, true);
        var (chunk, chunkResult) = await RoundTripAsync(lease, new AobMakerMessage
        {
            Type    = TypeCreateRecordTreeChunk,
            BatchId = begin.BatchId,
            Seq     = 0,
            Nodes   = MapNodes(nodes, verbatim, byteLengths, dropDowns),
        }, _timeouts.Create, changesTable: true, tag + " chunk", ct).ConfigureAwait(false);

        var (end, endResult) = await RoundTripAsync(lease, new AobMakerMessage
        {
            Type    = TypeCreateRecordTreeEnd,
            BatchId = begin.BatchId,
        }, _timeouts.Short, changesTable: false, tag + " end", CancellationToken.None).ConfigureAwait(false);

        // End counts what CE built. A plugin before RecordTreeReasonVersion answers a chunk
        // with the number SENT, and with success even when building it failed; after a refused
        // chunk either number may be the one that is known.
        int chunkCreated = chunk?.Created ?? 0;
        int created = chunkResult.Ok
            ? endResult.Ok ? end!.TotalCreated ?? chunkCreated : chunkCreated
            : Math.Max(chunkCreated, end?.TotalCreated ?? 0);
        switch (chunkResult.Outcome)
        {
            case AobMakerOutcome.Ok when created >= nodes.Count:
                return chunkResult with { Folder = folder, FolderUnsupported = tooOld };
            case AobMakerOutcome.Ok:
            case AobMakerOutcome.Refused:
                string why = !chunkResult.Ok ? chunkResult.Message ?? "no reason given"
                    : created > 0 ? "CE built fewer records than were sent"
                    : $"CE built none of the {nodes.Count} record(s) (a plugin before "
                      + $"{AobMakerResult.RecordTreeReasonVersion} does not say why)";
                string left = created > 0
                    ? $"{why} — {created} of {nodes.Count} record(s) are in CE; check CE before retrying"
                    : why;
                Log($"AobMaker {tag}: partial ({left})");
                return new AobMakerResult(AobMakerOutcome.Refused, left);
            default:
                return chunkResult;
        }
    }

    // ---------- Internals -----------------------------------------------

    /// <summary>Where a record tree finds its folder: the ID of the group header at the root,
    /// or that one has to be made. Neither = the plugin cannot place a tree (too old), or
    /// cannot say whether the folder is there.</summary>
    private async Task<(int? Id, bool Make, bool TooOld)> FindFolderAsync(AobMakerPipe.Lease lease, string folder, CancellationToken ct)
    {
        IReadOnlyList<string>? features = await AskFeaturesAsync(lease, ct).ConfigureAwait(false);
        if (features is null) return default;
        if (!features.Contains(FeatureParentId) || !features.Contains(FeaturePlainGroup)) return (null, false, true);
        var (reply, result) = await RoundTripAsync(lease, new AobMakerMessage
        {
            Type        = TypeFindRecords,
            Description = string.Empty,
            Group       = folder,
            Limit       = 1,
        }, _timeouts.Short, changesTable: false, $"{TypeFindRecords} → folder '{folder}'", ct).ConfigureAwait(false);
        return !result.Ok ? default : (reply!.GroupId, reply.GroupFound == false, false);
    }

    private static List<CeRecordNode> InNewFolder(string folder, IReadOnlyList<CeRecordNode> nodes)
    {
        var list = new List<CeRecordNode>(nodes.Count + 1) { new() { Description = folder, Group = true } };
        foreach (CeRecordNode n in nodes) list.Add(n with { Parent = n.Parent is { } p ? p + 1 : 0 });
        return list;
    }

    private Task<AobMakerResult> NavigateAsync(string type, string hexAddress, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(hexAddress)) return NotSent(type, "the address is empty");
        return SendAsync(new AobMakerMessage { Type = type, Address = hexAddress },
                         _timeouts.Short, changesTable: false, $"{type} → {hexAddress}", ct);
    }

    private Task<AobMakerResult> NotSent(string tag, string why)
    {
        Log($"AobMaker {tag}: not sent ({why})");
        return Task.FromResult(new AobMakerResult(AobMakerOutcome.NotSent, why));
    }

    private async Task<AobMakerResult> SendAsync(AobMakerMessage request, int timeoutMs, bool changesTable,
                                                 string logTag, CancellationToken ct)
    {
        using AobMakerPipe.Lease? lease = await _pipe.EnterAsync(ct).ConfigureAwait(false);
        if (lease is null)
        {
            Log($"AobMaker {logTag}: cancelled before it was sent");
            return new AobMakerResult(AobMakerOutcome.Cancelled);
        }
        var (_, result) = await RoundTripAsync(lease, request, timeoutMs, changesTable, logTag, ct).ConfigureAwait(false);
        if (!result.Ok) return result;
        if (request.AutoActivate)
            NoteBuild(result.Activated is null ? AobMakerPluginBuild.BeforeV20260930 : AobMakerPluginBuild.V20260930OrLater);
        // A plugin that does not know the folder member ignores it, and its reply is the same.
        return request.Group is { } folder && PluginBuild >= AobMakerPluginBuild.BeforeV20260930
            ? result with { Folder = folder }
            : result;
    }

    private Task<(AobMakerMessage? Reply, AobMakerResult Result)> RoundTripAsync(
        AobMakerPipe.Lease lease, AobMakerMessage request, int timeoutMs, bool changesTable,
        string logTag, CancellationToken ct) =>
        RoundTripAsync(lease, Encode(request), timeoutMs, changesTable, logTag, ct);

    /// <param name="changesTable">The request changes the user's table, so one that was
    /// delivered and not answered may still have taken effect.</param>
    private async Task<(AobMakerMessage? Reply, AobMakerResult Result)> RoundTripAsync(
        AobMakerPipe.Lease lease, byte[] request, int timeoutMs, bool changesTable,
        string logTag, CancellationToken ct)
    {
        AobMakerPipeReply raw = await lease.ExchangeAsync(request, timeoutMs, ct).ConfigureAwait(false);

        AobMakerMessage? reply = null;
        AobMakerResult result;
        if (raw.Payload is null)
        {
            result = new AobMakerResult(raw.Failure switch
            {
                AobMakerPipeFailure.Absent       => AobMakerOutcome.Unreachable,
                AobMakerPipeFailure.Busy         => AobMakerOutcome.Busy,
                AobMakerPipeFailure.AccessDenied => AobMakerOutcome.AccessDenied,
                AobMakerPipeFailure.TooLarge     => AobMakerOutcome.NotSent,
                AobMakerPipeFailure.TimedOut     => AobMakerOutcome.TimedOut,
                AobMakerPipeFailure.Cancelled    => AobMakerOutcome.Cancelled,
                _                                => AobMakerOutcome.NoReply,
            }, raw.Detail, MayHaveTakenEffect: changesTable && raw.Delivered);
        }
        else
        {
            reply = Parse(raw.Payload);
            result = reply switch
            {
                null => new AobMakerResult(AobMakerOutcome.NoReply, MayHaveTakenEffect: changesTable),
                { Success: true } => new AobMakerResult(AobMakerOutcome.Ok, reply.Message, reply.Activated),
                { Type: TypeError } when reply.Message == UnknownTypeMessage
                    => new AobMakerResult(AobMakerOutcome.NotSupported, reply.Message),
                _ => new AobMakerResult(AobMakerOutcome.Refused, reply.Message),
            };
        }

        Log($"AobMaker {logTag}: {result.Outcome}"
            + (result.Activated is { } on ? $" activated={on}" : string.Empty)
            + (string.IsNullOrEmpty(result.Message) ? string.Empty : $" ({result.Message})")
            + (result.MayHaveTakenEffect ? " — may have taken effect" : string.Empty));
        return (reply, result);
    }

    /// <summary>Null when the payload is not a reply. A process name is the plugin's
    /// ANSI bytes, which need not be UTF-8, so the text is decoded leniently then.</summary>
    private static AobMakerMessage? Parse(byte[] payload)
    {
        try { return JsonSerializer.Deserialize(payload, AobMakerJsonContext.Default.AobMakerMessage); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { /* try the lenient way */ }
        try { return JsonSerializer.Deserialize(Encoding.UTF8.GetString(payload), AobMakerJsonContext.Default.AobMakerMessage); }
        catch (JsonException) { return null; }
    }

    private string? FolderOrNull() => string.IsNullOrWhiteSpace(PushFolder) ? null : PushFolder.Trim();

    private void NoteBuild(AobMakerPluginBuild build)
    {
        if (Interlocked.Exchange(ref _build, (int)build) == (int)build) return;
        Log($"AobMaker plugin build: {build}");
        PluginBuildChanged?.Invoke(this, build);
    }

    /// <summary>Relaxed escaping keeps quotes, angle brackets and non-ASCII as UTF-8,
    /// which every plugin build reads; older ones do not decode \uXXXX.</summary>
    internal static byte[] Encode(AobMakerMessage msg)
    {
        MakeCtStorable(msg);
        return JsonSerializer.SerializeToUtf8Bytes(msg, AobMakerJsonContext.Relaxed.AobMakerMessage);
    }

    /// <summary>Every field CE keeps in the table, through
    /// <see cref="Export.TemplateExportHelpers.CtStorableText"/>. A name that holds such a
    /// character then fails to resolve in CE instead of truncating the user's table.
    /// File content is left alone: it is already an exported, escaped table.</summary>
    private static void MakeCtStorable(AobMakerMessage msg)
    {
        static string? Ct(string? s) => s is null ? null : Export.TemplateExportHelpers.CtStorableText(s);
        msg.Description = Ct(msg.Description);
        msg.Group       = Ct(msg.Group);
        msg.ParentDescription = Ct(msg.ParentDescription);
        msg.Script      = Ct(msg.Script);
        msg.Address     = Ct(msg.Address);
        if (msg.Records is { } records)
            foreach (AaScriptChildRecordWire r in records)
            {
                r.Description = Ct(r.Description)!;
                r.Address     = Ct(r.Address)!;
            }
        if (msg.Nodes is { } nodes)
            foreach (CeRecordNodeWire n in nodes)
            {
                n.Desc     = Ct(n.Desc)!;
                n.Addr     = Ct(n.Addr)!;
                n.Script   = Ct(n.Script);
                n.DropDown = Ct(n.DropDown);
            }
    }

    private static List<CeRecordNodeWire> MapNodes(IReadOnlyList<CeRecordNode> nodes, bool scriptVerbatim,
                                                   bool byteLengths, bool dropDowns)
    {
        var list = new List<CeRecordNodeWire>(nodes.Count);
        for (int i = 0; i < nodes.Count; ++i)
        {
            CeRecordNode n = nodes[i];
            bool scalar = n.ByteLength is not null && !byteLengths;
            list.Add(new CeRecordNodeWire
            {
                Id        = i,
                Parent    = n.Parent,
                Desc      = n.DropDown is not null && !dropDowns ? n.Description + n.NoteWithoutDropDown : n.Description,
                Addr      = n.Address,
                Group     = n.Group,
                Type      = n.Script is not null ? null : n.Group ? "Byte" : scalar ? n.ScalarType : n.Type,
                DropDown  = dropDowns ? n.DropDown : null,
                DropDownReadOnly = dropDowns && n.DropDown is not null && n.DropDownReadOnly,
                Hex       = n.ByteLength is not null,
                ByteLength = scalar ? null : n.ByteLength,
                Signed    = n.IsSigned,
                Length    = n.Length,
                Unicode   = n.Unicode,
                Collapsed = n.Collapsed,
                Offsets   = n.Offsets is { Count: > 0 } ? new List<int>(n.Offsets) : null,
                // A plugin that does not list the feature adds a line break itself.
                Script    = scriptVerbatim ? n.Script : TrimLastLineBreak(n.Script),
            });
        }
        return list;
    }

    private static string? TrimLastLineBreak(string? script)
    {
        if (script is null) return null;
        string trimmed = script.EndsWith("\r\n", StringComparison.Ordinal) ? script[..^2]
                       : script.EndsWith('\n') || script.EndsWith('\r')    ? script[..^1]
                       : script;
        return trimmed.Length == 0 ? script : trimmed;
    }

    private static List<AaScriptChildRecordWire>? MapRecords(IReadOnlyList<AaScriptChildRecord>? records)
    {
        if (records == null || records.Count == 0) return null;
        var list = new List<AaScriptChildRecordWire>(records.Count);
        foreach (var r in records)
        {
            list.Add(new AaScriptChildRecordWire
            {
                Description = r.Description,
                Address     = r.Address,
                ValueType   = (int)r.ValueType,
                IsSigned    = r.IsSigned,
                Offsets     = r.Offsets is null ? null : new List<int>(r.Offsets),
                Color       = r.Color,
            });
        }
        return list;
    }

    private static string StripHexPrefix(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s.Substring(2) : s;
    }

    private void Log(string line) => _logger?.Write(Constants.LogCategoryView, line);

    public void Dispose() => _pipe.Dispose();
}

/// <summary>
/// Wire model — every field optional except <c>type</c>. The CE plugin ignores
/// the fields a command does not use, so one class serves every command and
/// reply. Member order is wire order: plugin builds before v20260930 take the
/// first occurrence of a key, nested or not, so scalars come before arrays of
/// objects.
/// </summary>
internal sealed class AobMakerMessage
{
    [JsonPropertyName("type")]    public string  Type    { get; set; } = string.Empty;

    // Navigate*
    [JsonPropertyName("address")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Address { get; set; }

    // Response envelope
    [JsonPropertyName("success")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool    Success { get; set; }
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; set; }

    // CreateAAScript / CreateAAScriptWithRecords / CreateMemoryRecord shared
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }
    /// <summary>The folder of a script create.</summary>
    [JsonPropertyName("group")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Group { get; set; }
    [JsonPropertyName("script")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Script { get; set; }
    [JsonPropertyName("autoActivate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool    AutoActivate { get; set; }

    // CreateMemoryRecord-specific (ValueType also reused as per-record type
    // in CreateAAScriptWithRecords' nested array element). Default 0 = Byte
    // is a legitimate value, so we cannot use WhenWritingDefault — use
    // a nullable int instead and let the source-gen omit when null.
    [JsonPropertyName("valueType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    ValueType { get; set; }
    [JsonPropertyName("isSigned")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool    IsSigned { get; set; }

    // Reply to a create with autoActivate. Absent = not known.
    [JsonPropertyName("activated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool?   Activated { get; set; }

    // GetAttachedProcess reply
    [JsonPropertyName("processId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    ProcessId { get; set; }
    [JsonPropertyName("processName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProcessName { get; set; }

    // GetRecordValues reply
    [JsonPropertyName("statuses")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Statuses { get; set; }

    // CreateRecordTree* scalars
    [JsonPropertyName("totalNodes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    TotalNodes { get; set; }
    [JsonPropertyName("schema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    Schema { get; set; }
    [JsonPropertyName("batchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BatchId { get; set; }
    [JsonPropertyName("seq")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    Seq { get; set; }
    [JsonPropertyName("created")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    Created { get; set; }
    [JsonPropertyName("totalCreated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    TotalCreated { get; set; }
    [JsonPropertyName("parentId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    ParentId { get; set; }
    [JsonPropertyName("parentDescription")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentDescription { get; set; }

    // FindRecords
    [JsonPropertyName("limit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    Limit { get; set; }
    [JsonPropertyName("groupFound")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool?   GroupFound { get; set; }
    [JsonPropertyName("groupId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int?    GroupId { get; set; }

    // CreateRecordTreeBegin and GetCapabilities replies
    [JsonPropertyName("features")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Features { get; set; }

    // CreateAAScriptWithRecords-specific
    [JsonPropertyName("hideChildren")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool    HideChildren { get; set; }
    [JsonPropertyName("records")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AaScriptChildRecordWire>? Records { get; set; }

    [JsonPropertyName("nodes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CeRecordNodeWire>? Nodes { get; set; }

    // InjectTableFile
    [JsonPropertyName("fileName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileName { get; set; }
    [JsonPropertyName("content")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Content { get; set; }
}

/// <summary>
/// Per-record element of the <c>records[]</c> array sent with
/// <c>CreateAAScriptWithRecords</c>. Wire-only mirror of the public
/// <see cref="AaScriptChildRecord"/> — split so the public API can use
/// the strongly-typed <see cref="CeValueType"/> enum and an
/// <see cref="IReadOnlyList{T}"/> contract while the wire layer stays
/// tied to int + List for source-gen ergonomics.
/// </summary>
internal sealed class AaScriptChildRecordWire
{
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("address")]     public string Address     { get; set; } = string.Empty;
    [JsonPropertyName("valueType")]   public int    ValueType   { get; set; }
    [JsonPropertyName("isSigned")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool   IsSigned { get; set; }
    [JsonPropertyName("offsets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? Offsets { get; set; }
    [JsonPropertyName("color")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Color { get; set; }
}

/// <summary>Per-node element of <c>CreateRecordTreeChunk</c>'s <c>nodes[]</c>.
/// Defaults are omitted: the plugin reads an absent member as its default, and
/// older builds misread an explicit null.</summary>
internal sealed class CeRecordNodeWire
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("parent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Parent { get; set; }
    [JsonPropertyName("desc")] public string Desc { get; set; } = string.Empty;
    [JsonPropertyName("addr")] public string Addr { get; set; } = string.Empty;
    [JsonPropertyName("type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; set; }
    [JsonPropertyName("signed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Signed { get; set; }
    [JsonPropertyName("length")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Length { get; set; }
    [JsonPropertyName("byteLength")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ByteLength { get; set; }
    [JsonPropertyName("hex")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hex { get; set; }
    [JsonPropertyName("unicode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unicode { get; set; }
    [JsonPropertyName("collapsed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Collapsed { get; set; }
    [JsonPropertyName("group")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Group { get; set; }
    [JsonPropertyName("dropDown")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DropDown { get; set; }
    [JsonPropertyName("dropDownReadOnly")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DropDownReadOnly { get; set; }
    [JsonPropertyName("offsets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? Offsets { get; set; }
    [JsonPropertyName("script")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Script { get; set; }
}

[JsonSerializable(typeof(AobMakerMessage))]
[JsonSerializable(typeof(CeRecordNodeWire))]
[JsonSerializable(typeof(List<CeRecordNodeWire>))]
[JsonSerializable(typeof(AaScriptChildRecordWire))]
[JsonSerializable(typeof(List<AaScriptChildRecordWire>))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy   = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class AobMakerJsonContext : JsonSerializerContext
{
    private static AobMakerJsonContext? _relaxed;
    /// <summary>UnsafeRelaxedJsonEscaping context — see the writer comment in
    /// <see cref="AobMakerBridge.Encode"/>.</summary>
    public static AobMakerJsonContext Relaxed => _relaxed ??= new(new JsonSerializerOptions
    {
        Encoder                = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });
}
