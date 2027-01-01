// ValueSearchViewModel.cs — Value Search tab.
//
// CE-style First Scan / Next Scan UI surface. Wraps the Begin / Refine /
// End RPCs in a session-state-aware ViewModel so the user can:
//   1) Press First Scan with a value + dataType → server scans the whole
//      committed RW heap, filters non-managed via whatIsAt, opens a
//      session, populates the results grid.
//   2) Press Next Scan with one of seven scanTypes (exact / range /
//      changed / unchanged / increased / decreased / newValue) → server
//      prunes the session in place, grid refreshes.
//   3) Press Clear → server drops the session, grid empties.
//
// AOT-safe: CommunityToolkit.Mvvm source-gen + zero reflection.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.ViewModels;

public sealed partial class ValueSearchViewModel : ObservableObject
{
    private readonly BackendAdapter _backend;
    private readonly FileLogger     _logger;
    private CancellationTokenSource? _cts;
    private DispatcherTimer? _elapsedTimer;
    private Stopwatch?       _elapsedStopwatch;

    // Cross-VM bulk lane: value-scan is a long session op, mutually
    // exclusive with snapshot capture. Null in tests / single-VM use.
    private readonly BulkOperationGate? _bulkGate;
    private IDisposable? _bulkLease;

    public ValueSearchViewModel(BackendAdapter backend, FileLogger logger,
                                BulkOperationGate? bulkGate = null)
    {
        _backend = backend;
        _logger  = logger;
        _bulkGate = bulkGate;
        if (_bulkGate is not null)
            _bulkGate.PropertyChanged += (_, _) =>
            {
                FirstScanCommand.NotifyCanExecuteChanged();
                NextScanCommand.NotifyCanExecuteChanged();
                GroupFirstScanCommand.NotifyCanExecuteChanged();
                GroupNextScanCommand.NotifyCanExecuteChanged();
            };

        // Default dataType / scanType picks
        SelectedDataType  = "int32";
        SelectedScanType  = "exact";
        SelectedRefineType = "exact";   // most common Next-Scan usage
        SelectedEncoding  = "utf16";
        SelectedMatchMode = "contains";
    }

    // Aggregate "don't make me guess the width" pseudo-types. Selecting one
    // runs a First Scan across every concrete numeric width and merges the
    // results, so the user doesn't have to know whether the game stores a
    // stat as int32 / float / double. Every width keeps a server session of its
    // own, and Next Scan refines each of them.
    public const string AggregateNoByte = "numeric (no 1-byte)";
    public const string AggregateAll    = "numeric (all widths)";

    public string[] DataTypes { get; } = new[]
    {
        "int8", "uint8", "int16", "uint16", "int32", "uint32",
        "int64", "uint64", "float", "double", "string",
        AggregateNoByte, AggregateAll,
    };

    // Concrete widths each aggregate expands into. "no 1-byte" drops int8 /
    // uint8 because single-byte matches are overwhelmingly false positives
    // on a value like 100; "all widths" includes them for completeness.
    private static readonly string[] AggregateNoByteTypes =
    {
        "int16", "uint16", "int32", "uint32", "int64", "uint64", "float", "double",
    };
    private static readonly string[] AggregateAllTypes =
    {
        "int8", "uint8", "int16", "uint16", "int32", "uint32",
        "int64", "uint64", "float", "double",
    };

    public bool IsAggregateMode =>
        string.Equals(SelectedDataType, AggregateNoByte, StringComparison.Ordinal) ||
        string.Equals(SelectedDataType, AggregateAll,    StringComparison.Ordinal);

    /// <summary>What a First Scan was started with. It takes many round trips, and the boxes stay
    /// editable for the next one meanwhile.</summary>
    private sealed record FirstScanInput(
        string DataType, string ScanType, string Value, string? ValueTo, double? Tolerance,
        int Limit, int MaxCandidates, bool? Parallel)
    {
        public string[]? Widths => WidthsOf(DataType);
    }

    /// <summary>The widths of an aggregate type; null for any other.</summary>
    private static string[]? WidthsOf(string dataType) => dataType switch
    {
        AggregateAll    => AggregateAllTypes,
        AggregateNoByte => AggregateNoByteTypes,
        _               => null,
    };

    public string[] ScanTypes { get; } = new[] { "exact", "range" };

    public string[] RefineTypes { get; } = new[]
    {
        "exact", "range", "newValue",
        "changed", "unchanged", "increased", "decreased",
    };

    public string[] Encodings  { get; } = new[] { "utf16", "utf8", "ascii" };
    public string[] MatchModes { get; } = new[] { "contains", "exact" };

    /// <summary>Raw scan hits (every candidate the backend returned). The grid
    /// binds to <see cref="FilteredResults"/>; this stays the unfiltered store
    /// so toggling the filters re-derives the view without re-scanning.</summary>
    public ObservableCollection<ValueSearchRow> Results { get; } = new();

    /// <summary>View over <see cref="Results"/> after applying
    /// <see cref="IgnoreSystemAssemblies"/> + <see cref="ResultFilter"/>. This
    /// is what the results DataGrid binds to.</summary>
    public ObservableCollection<ValueSearchRow> FilteredResults { get; } = new();

    /// <summary>When true, hide hits in engine / framework assemblies
    /// (UnityEngine, System, Cinemachine, …) so the grid shows game-code hits
    /// only. Defaults on — a value like 65 otherwise matches thousands of
    /// engine objects (see the Cinemachine.* noise). Toggling re-filters the
    /// existing results in place.</summary>
    [ObservableProperty] private bool _ignoreSystemAssemblies = true;
    partial void OnIgnoreSystemAssembliesChanged(bool value) => RefreshResultView();

    /// <summary>Case-insensitive substring filter over the results grid —
    /// matches Class / Field / Type / Instance / Address. Empty shows all
    /// (subject to <see cref="IgnoreSystemAssemblies"/>).</summary>
    [ObservableProperty] private string _resultFilter = string.Empty;
    partial void OnResultFilterChanged(string value) => RefreshResultView();

    // Engine / framework assemblies and namespaces hidden when
    // IgnoreSystemAssemblies is on. An entry matches as a whole word, so a name
    // that continues it without a separator (UnityEngine after Unity) needs an
    // entry of its own.
    private static readonly string[] SystemPrefixes =
    {
        "Unity", "UnityEngine", "UnityEngineInternal", "UnityEditor", "UnityEditorInternal",
        "UnityScript", "UnityStandardAssets",
        "System", "Mono", "Microsoft", "mscorlib", "netstandard",
        "Cinemachine", "Newtonsoft", "TMPro", "DG.Tweening", "Spine",
    };

    /// <summary>True when an assembly name or a dotted type name starts with an engine /
    /// framework entry. The entry has to end there: a game's own "Systems.Inventory" or
    /// "MonoPlayer" is not a system name.</summary>
    public static bool IsSystemName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (string p in SystemPrefixes)
            if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase)
                && (name.Length == p.Length || !char.IsLetterOrDigit(name[p.Length]))) return true;
        return false;
    }

    /// <summary>True for a type of the engine or a framework. The class name counts when there
    /// is no assembly to go by, because it can then carry the namespace; next to a known
    /// assembly it is the game's own choice of word.</summary>
    internal static bool IsSystemType(string? assembly, string? ns, string? className)
        => IsSystemName(assembly) || IsSystemName(ns)
        || (string.IsNullOrWhiteSpace(assembly) && IsSystemName(className));

    public static bool IsSystemRow(ValueSearchRow r)
        => IsSystemType(r.Assembly, r.Namespace, r.Class);

    /// <summary>Rebuild <see cref="FilteredResults"/> from <see cref="Results"/>
    /// applying the assembly toggle + substring filter. Cheap O(n) rebuild —
    /// result sets are capped at <see cref="Limit"/>.</summary>
    private void RefreshResultView()
    {
        FilteredResults.Clear();
        string filter = ResultFilter ?? string.Empty;
        bool hasFilter = filter.Length > 0;
        bool hideSys   = IgnoreSystemAssemblies;
        foreach (ValueSearchRow r in Results)
        {
            if (hideSys && IsSystemRow(r)) continue;
            if (hasFilter && !RowMatchesFilter(r, filter)) continue;
            FilteredResults.Add(r);
        }
    }

    private static bool RowMatchesFilter(ValueSearchRow r, string filter)
        => r.ClassDisplay.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || r.Field.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || r.FieldType.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || r.InstanceAddr.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || r.Address.Contains(filter, StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FirstScanCommand))]
    [NotifyPropertyChangedFor(nameof(IsStringMode))]
    [NotifyPropertyChangedFor(nameof(IsNumericMode))]
    [NotifyPropertyChangedFor(nameof(IsAggregateMode))]
    [NotifyPropertyChangedFor(nameof(NeedsValueTo))]
    private string _selectedDataType = "int32";

    public bool IsStringMode  => string.Equals(SelectedDataType, "string", StringComparison.Ordinal);
    public bool IsNumericMode => !IsStringMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsValueTo))]
    private string _selectedScanType = "exact";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsValueTo))]
    private string _selectedRefineType = "exact";

    [ObservableProperty] private string _selectedEncoding   = "utf16";
    [ObservableProperty] private string _selectedMatchMode  = "contains";

    /// <summary>Whether the upper bound is shown: First Scan and Next Scan share the box.</summary>
    public bool NeedsValueTo => IsNumericMode && (FirstScanIsRange || NextScanIsRange);

    private bool FirstScanIsRange => string.Equals(SelectedScanType,   "range", StringComparison.Ordinal);
    private bool NextScanIsRange  => string.Equals(SelectedRefineType, "range", StringComparison.Ordinal);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FirstScanCommand))]
    private string _valueText = string.Empty;

    [ObservableProperty] private string _valueToText  = string.Empty;
    // Default 0.5 matches CE's "Rounded (default)" float-exact semantics:
    // searching for float 32 catches anything in [31.5, 32.5). Game HUDs
    // round float HP/MP/coins to int display, so this is the value almost
    // every CT author actually wants. Set to 0 for exact-binary match
    // (rarely useful — IEEE-754 floats accumulate FP drift).
    [ObservableProperty] private string _toleranceText = "0.5";
    [ObservableProperty] private int    _limit          = 10000;

    /// <summary>The most rows the DLL sends in one scan reply.</summary>
    internal const int MaxDisplayRows = 50000;

    private int DisplayLimit => Math.Clamp(Limit, 1, MaxDisplayRows);

    /// <summary>Max managed candidates the DLL RETAINS for refine — decoupled
    /// from the display <see cref="Limit"/> (only Limit rows cross the pipe).
    /// High so a COMMON value's specific instance survives the first scan and
    /// refine can narrow to it. The DLL clamps this by bitness (32-bit Mono →
    /// 50000 since the DLL shares the game's address space; x64 → up to
    /// 1,000,000), so it's a request, not a guarantee.</summary>
    [ObservableProperty] private int    _maxCandidates  = DefaultMaxCandidates;
    private const int DefaultMaxCandidates = 200000;

    /// <summary>Multi-threaded scanning. On by default (cores−2 worker threads ⇒
    /// much faster). Turn OFF for games whose anti-tamper reacts to many threads
    /// hammering memory in parallel — the scan then runs single-threaded (slower
    /// but lower-profile). Safe on Mono either way: the parallel parts only read
    /// process memory, so no GC/BDWGC interaction regardless of this setting.</summary>
    [ObservableProperty] private bool   _parallelScan   = true;

    /// <summary>
    /// Reveal toggle for the scan-tuning strip (Limit / Max candidates /
    /// Parallel / string Encoding + Match). Those are set once per session and
    /// would only take height from the results grid; the strip is out
    /// of the layout entirely while this is false.
    /// See docs/ui-spec.md -> Chrome density.
    /// </summary>
    [ObservableProperty] private bool _showScanOptionsPanel;

    /// <summary>Wire form of <see cref="ParallelScan"/> for the backend's optional
    /// <c>parallel</c> arg: <c>null</c> when ON (omitted from the request → the
    /// DLL's <c>args.value("parallel", true)</c> default applies = full parallel),
    /// <c>false</c> when OFF (sent → server caps the scan to a single thread). This
    /// honours the "only sent when OFF" contract documented on BackendAdapter and
    /// the DLL handlers, instead of always transmitting a redundant <c>true</c>.</summary>
    /// <remarks><c>internal</c> only so the regression test can pin the
    /// null-when-ON / false-when-OFF wire contract (efd19b0).</remarks>
    internal bool? ParallelArg => ParallelScan ? (bool?)null : false;

    /// <summary>First-Scan status fragment for the retain/display decouple
    /// (1aabf94): only appended when the DLL RETAINED more managed candidates
    /// than the <paramref name="shown"/> rows that crossed the pipe, so the
    /// user knows a refine can still reach instances not currently listed.
    /// Empty when retained ≤ shown (no decouple to report).
    /// <c>internal static</c> + pure so it can be unit-tested directly.</summary>
    internal static string RetainNote(int retained, int shown)
        => retained > shown ? $" — {retained:N0} retained for refine" : string.Empty;

    /// <summary>Next-Scan status fragment: how many of the remaining candidates the grid holds
    /// when some were left out (<paramref name="cut"/>), and how many of those the filters let
    /// through.</summary>
    internal static string RefineShownNote(int listed, int visible, long total, bool cut)
    {
        if (!cut)
            return visible != listed ? $" (showing {visible} after filters)" : string.Empty;
        string filtered = visible != listed ? $", {visible} left after filters" : string.Empty;
        return $" (showing {listed} of {total}{filtered}; raise Limit or refine again to see the rest)";
    }

    /// <summary>The Tol box as a number; null when it is not one, which leaves the DLL's default.</summary>
    private double? Tolerance
        => double.TryParse(ToleranceText, NumberStyles.Float, CultureInfo.InvariantCulture, out double t)
           && double.IsFinite(t) ? t : null;

    /// <summary>First-Scan status fragment naming WHY the result set was capped,
    /// so the user knows whether to raise Max candidates or search more narrowly.
    /// Raw-scan truncation takes priority over retain-set truncation
    /// (a capped raw scan is the more fundamental limit); empty when neither
    /// cap was hit. <c>internal static</c> + pure for direct unit testing.</summary>
    internal static string ScanTruncationNote(
        bool rawTruncated, bool retainTruncated, int retainCap)
        => rawTruncated
            ? " ⚠ raw scan capped — more matches exist than were read, so an instance may be missing; "
              + "use a more specific type or value (refining cannot bring it back)."
            : retainTruncated
                ? $" ⚠ retained set capped at {retainCap:N0} — raise Max candidates to keep more."
                : string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(EndSessionCommand))]
    [NotifyPropertyChangedFor(nameof(HasSession))]
    private string? _sessionId;

    // Remember the concrete dataType of the active single session so
    // NextScanAsync encodes integer refine values losslessly even if the user
    // hasn't changed SelectedDataType (or changed it mid-session).
    private string _activeSessionDataType = "int32";

    /// <summary>
    /// Aggregate ("numeric ...") mode keeps ONE live refine session per concrete
    /// width (the DLL's SessionManager already holds many sessions concurrently),
    /// so Next Scan can refine every width and merge — instead of the old
    /// fan-out-then-close one-shot. Empty in single-type mode (that uses
    /// <see cref="SessionId"/>). Each entry is (sessionId, dataType, candidates it holds).
    /// </summary>
    private readonly List<(string id, string type, long count)> _multiSessions = new();

    public bool HasSession => !string.IsNullOrEmpty(SessionId) || _multiSessions.Count > 0;

    /// <summary>Shown when the DLL no longer holds the scan session. The session id
    /// is cleared with it, so Next Scan is disabled until a new First Scan.</summary>
    internal const string SessionExpiredMessage =
        "The scan session no longer exists in the game (idle for too long, or the connection was replaced). Run First Scan again.";

    private static bool IsSessionGone(string? error)
        => error is not null && error.Contains("session_not_found", StringComparison.OrdinalIgnoreCase);

    /// <summary>Raise the session-derived gates after the multi-session list
    /// changes (it isn't an observable property, so notify by hand).</summary>
    private void NotifyMultiSessionChanged()
    {
        OnPropertyChanged(nameof(HasSession));
        NextScanCommand.NotifyCanExecuteChanged();
        EndSessionCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Close every live session (single + per-width) and clear state.
    /// Best-effort — a failed End is non-fatal (server expiry reaps it). Takes no token:
    /// the ids are forgotten here, so an End that was not sent would leave its session
    /// in the game.</summary>
    private async Task CloseAllSessionsAsync()
    {
        if (!string.IsNullOrEmpty(SessionId))
        {
            try { await _backend.EndValueScanAsync(SessionId!, CancellationToken.None).ConfigureAwait(true); }
            catch { /* best-effort */ }
            SessionId = null;
        }
        if (_multiSessions.Count > 0)
        {
            foreach ((string id, _, _) in _multiSessions.ToArray())
            {
                try { await _backend.EndValueScanAsync(id, CancellationToken.None).ConfigureAwait(true); }
                catch { /* best-effort */ }
            }
            _multiSessions.Clear();
            NotifyMultiSessionChanged();
        }
    }

    /// <summary>Forgets the results and the sessions of the game that was left. The game
    /// ends the sessions of a client that disconnects, so nothing is sent. The inputs
    /// stay. A scan that is still running ends without writing to the tab.</summary>
    public void ResetForNewConnection()
    {
        _cts?.Cancel();
        _cts = null;
        StopElapsedTimer();
        SessionId = null;
        _multiSessions.Clear();
        NotifyMultiSessionChanged();
        Results.Clear();
        FilteredResults.Clear();
        SelectedRow = null;
        GroupSessionId = null;
        _groupAll.Clear();
        GroupResults.Clear();
        SelectedGroupRow = null;
        StatusMessage = ReadyStatus;
        ErrorMessage  = null;
    }

    /// <summary>Whether <see cref="ResetForNewConnection"/> ran since the scan that owns
    /// <paramref name="cts"/> began. A cancel by the user leaves the source in place: such a
    /// scan keeps what it has.</summary>
    private bool WasReset(CancellationTokenSource cts) => !ReferenceEquals(_cts, cts);

    /// <summary>To be called after every await of a scan, before it touches the tab.</summary>
    private void ThrowIfReset(CancellationTokenSource cts)
    {
        if (WasReset(cts)) throw new OperationCanceledException();
    }

    private const string ReadyStatus = "Pick a dataType, type a value, press First Scan.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FirstScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(EndSessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(GroupFirstScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(GroupNextScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(GroupEndSessionCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _statusMessage = ReadyStatus;
    [ObservableProperty] private string? _errorMessage;

    [ObservableProperty] private ValueSearchRow? _selectedRow;

    /// <summary>Raised when the user activates a row (double-click).
    /// MainWindowViewModel cross-tabs to the Inspector via FocusOnInstance
    /// — same plumbing as the Address Lookup tab.</summary>
    public event Action<ValueSearchRow>? NavigateToInspectorRequested;
    public event Action<ValueSearchRow>? WriteValueRequested;

    [RelayCommand(CanExecute = nameof(CanFirstScan))]
    public async Task FirstScanAsync()
    {
        _cts?.Cancel();
        CancellationTokenSource cts = _cts = new();
        CancellationToken ct = cts.Token;

        IsBusy = true; ErrorMessage = null;
        _bulkLease = _bulkGate?.TryEnter("Value search");
        Results.Clear();
        FilteredResults.Clear();
        StartElapsedTimer("Scanning");

        var input = new FirstScanInput(
            SelectedDataType, SelectedScanType, ValueText,
            FirstScanIsRange ? ValueToText ?? string.Empty : null, Tolerance, Limit, MaxCandidates, ParallelArg);
        string encoding = SelectedEncoding, matchMode = SelectedMatchMode;

        // If any previous session is alive (single OR per-width aggregate), free
        // it before opening a new one.
        if (HasSession)
            await CloseAllSessionsAsync().ConfigureAwait(true);

        var sw = Stopwatch.StartNew();
        try
        {
            ThrowIfReset(cts);
            BeginValueScanResult result;
            if (string.Equals(input.DataType, "string", StringComparison.Ordinal))
            {
                result = await _backend.ScanStringAsync(
                    input.Value, encoding, matchMode, input.Limit,
                    parallel: input.Parallel, ct: ct)
                    .ConfigureAwait(true);
            }
            else
            {
                // Aggregate "any numeric width" mode: encode per concrete width
                // so 64-bit integers stay lossless and fractional inputs skip
                // integer widths cleanly.
                if (input.Widths is { } widths)
                {
                    await RunAggregateFirstScanAsync(input, widths, sw, cts).ConfigureAwait(true);
                    return;
                }

                if (!ValueScanWireEncoder.TryEncodeNumericArg(
                        input.DataType, input.Value, out JsonElement valEl, out string valErr))
                {
                    ErrorMessage  = valErr;
                    StatusMessage = "First Scan failed.";
                    return;
                }
                JsonElement? valToEl = null;
                if (input.ValueTo is not null)
                {
                    if (!ValueScanWireEncoder.TryEncodeNumericArg(
                            input.DataType, input.ValueTo, out JsonElement vtEl, out string vtErr))
                    {
                        ErrorMessage  = $"Range upper bound: {vtErr}";
                        StatusMessage = "First Scan failed.";
                        return;
                    }
                    valToEl = vtEl;
                }

                result = await _backend.BeginValueScanAsync(
                    input.DataType, input.ScanType, valEl,
                    valToEl, input.Limit, input.Tolerance, retainCap: input.MaxCandidates,
                    parallel: input.Parallel, ct: ct).ConfigureAwait(true);
                _activeSessionDataType = input.DataType;
            }
            ThrowIfReset(cts);

            if (string.Equals(result.Error, "cancelled", StringComparison.Ordinal))
            {
                StatusMessage = "Scan cancelled.";
                return;
            }
            if (!string.IsNullOrEmpty(result.Error))
            {
                ErrorMessage = result.Error;
                StatusMessage = "First Scan failed.";
                return;
            }

            SessionId = string.IsNullOrEmpty(result.SessionId) ? null : result.SessionId;
            foreach (var c in result.Candidates)
                Results.Add(new ValueSearchRow(c));
            RefreshResultView();

            sw.Stop();
            string sessionNote = HasSession ? $", session={SessionId}" : " (one-shot, no session)";
            string shownNote = FilteredResults.Count != Results.Count
                ? $" (showing {FilteredResults.Count} after filters)" : string.Empty;
            // Retain/display are decoupled: TotalCandidates = managed matches KEPT
            // for refine; Results.Count = rows actually shown. Surface both + the
            // reason for any truncation so the user knows whether to raise
            // Max candidates or just refine.
            int retained = result.TotalCandidates;
            string retainNote = RetainNote(retained, Results.Count);
            string truncNote  = ScanTruncationNote(
                result.RawTruncated, result.RetainTruncated, result.RetainCap);
            StatusMessage =
                $"{Results.Count} shown{shownNote}{retainNote}; dropped {result.DroppedNonManaged} non-managed; " +
                $"scanned {result.ScannedBytes / (1024 * 1024)} MB in {sw.ElapsedMilliseconds} ms{sessionNote}.{truncNote}";
        }
        catch (Exception) when (WasReset(cts)) { /* the game was left; the tab is not this scan's any more */ }
        catch (OperationCanceledException) { StatusMessage = "Scan cancelled."; }
        catch (Exception ex)
        {
            ErrorMessage  = $"{ex.GetType().Name}: {ex.Message}";
            StatusMessage = "First Scan failed.";
            _logger.Write(Constants.LogCategoryView, $"ValueSearch.FirstScan failed: {ex.Message}");
        }
        finally
        {
            StopElapsedTimer();
            IsBusy = false;
            _bulkLease?.Dispose(); _bulkLease = null;
        }
    }

    /// <summary>
    /// Fan-out First Scan for the aggregate "any numeric width" modes. Runs
    /// one <c>beginValueScan</c> per concrete width, merges the unique hit
    /// addresses into <see cref="Results"/> (<see cref="Limit"/> rows, shared
    /// between the widths), and RETAINS each width's session in
    /// <see cref="_multiSessions"/> so Next Scan can refine every width and
    /// re-merge (the DLL's SessionManager holds them all concurrently). A scan
    /// that stops early keeps the sessions of the widths it finished. Arguments that
    /// fit no width fail the scan; a width that has no such value is skipped.
    /// </summary>
    private async Task RunAggregateFirstScanAsync(
        FirstScanInput input, string[] widths, Stopwatch sw, CancellationTokenSource cts)
    {
        if (UnusableArgError(widths, input.Value, input.ValueTo) is { } unusable)
        {
            ErrorMessage  = unusable;
            StatusMessage = "First Scan failed.";
            return;
        }

        CancellationToken ct = cts.Token;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newSessions = new List<(string id, string type, long count)>();
        long totalScannedBytes = 0;
        long totalDropped = 0;
        int  typesScanned = 0;
        bool cancelled = false;
        string? firstError = null;
        var perWidth    = new List<List<ValueScanCandidate>>();
        var rawCut      = new List<string>();
        var retainedCut = new List<string>();
        // Every width keeps a set of its own, so the untouched default is left to the
        // DLL, which keeps fewer in a 32-bit game.
        int? retainCap = input.MaxCandidates == DefaultMaxCandidates ? null : input.MaxCandidates;

        // Reuse window for the DLL-side reverse-lookup index. Every width in
        // this fan-out scans the same heap, so the instance-base index is
        // identical — building it once (~48s on a large 32-bit Mono heap) and
        // reusing it for the remaining widths turns an N×48s wait into one.
        // The window must comfortably exceed the whole sweep's wall time; the
        // per-width scan itself is bounded, so 5 min is safe. The first width's
        // call still pays the full build (cache empty / stale), the rest copy.
        const int kReuseIndexMs = 5 * 60 * 1000;

        foreach (string type in widths)
        {
            if (ct.IsCancellationRequested) { cancelled = true; break; }

            // Encode per concrete width — skips widths without such a value
            // (e.g. fractional "3.7" skips integer widths; huge 64-bit
            // timestamps skip 16/32-bit widths while preserving full 64-bit
            // precision for int64/uint64).
            if (!TryFitWidth(type, input.Value, input.ValueTo, out JsonElement valEl, out JsonElement? valToEl))
                continue;

            BeginValueScanResult r;
            try
            {
                r = await _backend.BeginValueScanAsync(
                    type, input.ScanType, valEl, valToEl, input.Limit, input.Tolerance, retainCap: retainCap,
                    reuseIndexMs: kReuseIndexMs, parallel: input.Parallel, ct: ct)
                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException) { cancelled = true; break; }
            catch (Exception ex)
            {
                firstError ??= $"{type}: {ex.Message}";
                continue;
            }
            ThrowIfReset(cts);

            if (string.Equals(r.Error, "cancelled", StringComparison.Ordinal)) { cancelled = true; break; }
            if (!string.IsNullOrEmpty(r.Error))
            {
                // Failed width — close its session if one was opened, then skip.
                if (!string.IsNullOrEmpty(r.SessionId))
                {
                    try { await _backend.EndValueScanAsync(r.SessionId!, CancellationToken.None).ConfigureAwait(true); }
                    catch { /* best-effort */ }
                }
                firstError ??= $"{type}: {r.Error}";
                continue;
            }

            // Retain this width's session so Next Scan can refine it.
            if (!string.IsNullOrEmpty(r.SessionId))
                newSessions.Add((r.SessionId!, type, r.TotalCandidates));

            typesScanned++;
            totalScannedBytes = Math.Max(totalScannedBytes, r.ScannedBytes);
            totalDropped += r.DroppedNonManaged;

            if (r.RawTruncated)         rawCut.Add(type);
            else if (r.RetainTruncated) retainedCut.Add(type);
            foreach (ValueScanCandidate c in r.Candidates) seen.Add(c.Address);
            perWidth.Add(r.Candidates);
        }

        ThrowIfReset(cts);
        foreach (ValueScanCandidate c in ShareRows(perWidth, c => c.Address, input.Limit))
            Results.Add(new ValueSearchRow(c));
        bool truncated = seen.Count > Results.Count;

        SessionId = null;
        // If a value/error left us with NO usable sessions, don't pretend we have
        // one; otherwise retain them so Next Scan refines every width.
        if (Results.Count == 0 && firstError is not null && newSessions.Count == 0)
        {
            _multiSessions.Clear();
            NotifyMultiSessionChanged();
            RefreshResultView();
            sw.Stop();
            ErrorMessage  = firstError;
            StatusMessage = "First Scan failed.";
            return;
        }
        _multiSessions.Clear();
        _multiSessions.AddRange(newSessions);
        NotifyMultiSessionChanged();
        RefreshResultView();
        sw.Stop();

        if (firstError is not null)
            ErrorMessage = $"some widths errored (first: {firstError})";

        string trunc = truncated ? $" (truncated at limit={input.Limit}, shared between the widths)" : string.Empty;
        string cutNote =
            (rawCut.Count == 0 ? string.Empty
                : $" ⚠ {string.Join(", ", rawCut)}: more matches exist than were read — search a more specific type or value.")
            + (retainedCut.Count == 0 ? string.Empty
                : $" ⚠ {string.Join(", ", retainedCut)}: only the first matches are kept for Next Scan — raise Max candidates to keep more.");
        string shownNote = FilteredResults.Count != Results.Count
            ? $" (showing {FilteredResults.Count} after filters)" : string.Empty;
        string refineNote = _multiSessions.Count > 0
            ? $" (Next Scan refines all {_multiSessions.Count} width(s))"
            : " (one-shot)";
        StatusMessage =
            (cancelled ? "Scan cancelled — " : string.Empty)
            + $"{Results.Count} unique hit(s){shownNote} across {typesScanned} numeric width(s){trunc}; "
            + $"dropped {totalDropped} non-managed; scanned {totalScannedBytes / (1024 * 1024)} MB "
            + $"in {sw.ElapsedMilliseconds} ms{refineNote}.{cutNote}";
    }

    /// <summary>Why the value, with the upper bound where there is one, cannot be searched in
    /// <paramref name="types"/>: it is no number, or none of them has such a value. Null when at
    /// least one has.</summary>
    private static string? UnusableArgError(IReadOnlyList<string> types, string rawVal, string? rawValTo)
    {
        if (!ValueWidthFit.IsNumber(rawVal, out string error)) return error;
        if (rawValTo is not null && !ValueWidthFit.IsNumber(rawValTo, out error)) return $"Range upper bound: {error}";
        if (types.Any(t => TryFitWidth(t, rawVal, rawValTo, out _, out _))) return null;
        string wanted = rawValTo is null ? $"hold {rawVal.Trim()}" : $"hold a value from {rawVal.Trim()} to {rawValTo.Trim()}";
        return $"None of the scanned widths ({string.Join(", ", types)}) can {wanted}.";
    }

    /// <summary>The arguments of a scan for one width. False when no value of it can match.</summary>
    private static bool TryFitWidth(
        string type, string rawVal, string? rawValTo, out JsonElement value, out JsonElement? valueTo)
    {
        valueTo = null;
        if (rawValTo is null) return ValueWidthFit.TryExact(type, rawVal, out value);
        if (!ValueWidthFit.TryRange(type, rawVal, rawValTo, out value, out JsonElement upper)) return false;
        valueTo = upper;
        return true;
    }

    /// <summary>Up to <paramref name="limit"/> rows of <paramref name="groups"/>, one per
    /// <paramref name="key"/>, in the order of the groups. The groups take turns, each adding its
    /// next row that no other has shown, so a long group cannot hide a short one, not even with
    /// a row both hold.</summary>
    internal static List<T> ShareRows<T>(IReadOnlyList<List<T>> groups, Func<T, string> key, int limit)
    {
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var taken = groups.Select(_ => new List<T>()).ToList();
        var next  = new int[groups.Count];
        bool any = true;
        while (any && shown.Count < limit)
        {
            any = false;
            for (int i = 0; i < groups.Count && shown.Count < limit; i++)
            {
                while (next[i] < groups[i].Count)
                {
                    T row = groups[i][next[i]++];
                    if (!shown.Add(key(row))) continue;
                    taken[i].Add(row);
                    any = true;
                    break;
                }
            }
        }
        return taken.SelectMany(rows => rows).ToList();
    }

    [RelayCommand(CanExecute = nameof(CanNextScan))]
    public async Task NextScanAsync()
    {
        if (!HasSession) return;
        _cts?.Cancel();
        CancellationTokenSource cts = _cts = new();
        CancellationToken ct = cts.Token;

        IsBusy = true; ErrorMessage = null;
        _bulkLease = _bulkGate?.TryEnter("Value search");
        StartElapsedTimer("Refining");
        var sw = Stopwatch.StartNew();
        try
        {
            // Read once: the boxes stay editable while the widths are refined.
            string refineType = SelectedRefineType;
            bool   isRange    = NextScanIsRange;
            bool   needsArg   = refineType is "exact" or "range" or "newValue";

            // Aggregate mode: refine every per-width session and re-merge,
            // encoding per width so 64-bit integers stay exact.
            if (_multiSessions.Count > 0)
            {
                string? rawV  = needsArg ? ValueText ?? string.Empty : null;
                string? rawVt = isRange ? ValueToText ?? string.Empty : null;
                await NextScanMultiAsync(refineType, rawV, rawVt, sw, cts).ConfigureAwait(true);
                return;
            }

            JsonElement? valEl = null, valToEl = null;
            if (needsArg)
            {
                if (!ValueScanWireEncoder.TryEncodeNumericArg(
                        _activeSessionDataType, ValueText, out JsonElement ve, out string verr))
                {
                    ErrorMessage  = $"Refine mode '{refineType}': {verr}";
                    StatusMessage = "Next Scan failed.";
                    return;
                }
                valEl = ve;
                if (isRange)
                {
                    if (!ValueScanWireEncoder.TryEncodeNumericArg(
                            _activeSessionDataType, ValueToText, out JsonElement vte, out string vterr))
                    {
                        ErrorMessage  = $"Range refine upper bound: {vterr}";
                        StatusMessage = "Next Scan failed.";
                        return;
                    }
                    valToEl = vte;
                }
            }

            RefineValueScanResult result = await _backend.RefineValueScanAsync(
                SessionId!, refineType, valEl, valToEl, DisplayLimit, Tolerance, ct).ConfigureAwait(true);
            ThrowIfReset(cts);

            if (IsSessionGone(result.Error))
            {
                SessionId     = null;
                ErrorMessage  = SessionExpiredMessage;
                StatusMessage = "Next Scan failed.";
                return;
            }
            if (!string.IsNullOrEmpty(result.Error))
            {
                ErrorMessage = result.Error;
                StatusMessage = "Next Scan failed.";
                return;
            }

            Results.Clear();
            foreach (var c in result.Candidates)
                Results.Add(new ValueSearchRow(c));
            RefreshResultView();

            sw.Stop();
            string shownNote = RefineShownNote(Results.Count, FilteredResults.Count,
                result.TotalCandidates, cut: result.TotalCandidates > Results.Count);
            StatusMessage = $"refined '{refineType}' — {result.TotalCandidates} remaining{shownNote}, removed {result.Removed} this round ({sw.ElapsedMilliseconds} ms).";
        }
        catch (Exception) when (WasReset(cts)) { /* the game was left; the tab is not this scan's any more */ }
        catch (OperationCanceledException) { StatusMessage = "Next Scan cancelled."; }
        catch (Exception ex)
        {
            ErrorMessage  = $"{ex.GetType().Name}: {ex.Message}";
            StatusMessage = "Next Scan failed.";
        }
        finally
        {
            StopElapsedTimer();
            IsBusy = false;
            _bulkLease?.Dispose(); _bulkLease = null;
        }
    }

    /// <summary>
    /// Next Scan for aggregate mode: refine each retained per-width session with
    /// the same comparator + value, merge the surviving unique addresses
    /// (<see cref="Limit"/> rows, shared between the widths), and
    /// report aggregate remaining/removed counts. A width whose session no longer
    /// exists is dropped from the set (the shown rows stay when none is left);
    /// other errors keep the session and are surfaced. A width that cannot hold the value has
    /// no candidate left: its session ends and its candidates count as removed. Arguments that
    /// fit no width leave the rows and the sessions as they are. A cancel counts until the
    /// first width is refined; after that the rest follow, so every width and the
    /// rows stand at the same step. Caller owns the elapsed timer + IsBusy.
    /// </summary>
    private async Task NextScanMultiAsync(
        string refineType, string? rawVal, string? rawValTo, Stopwatch sw, CancellationTokenSource cts)
    {
        if (rawVal is not null
            && UnusableArgError(_multiSessions.Select(s => s.type).ToList(), rawVal, rawValTo) is { } unusable)
        {
            ErrorMessage  = $"Refine mode '{refineType}': {unusable}";
            StatusMessage = "Next Scan failed.";
            return;
        }

        var seen      = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var survivors = new List<(string id, string type, long count)>();
        var unfit     = new List<(string id, string type, long count)>();
        long totalRemaining = 0, totalRemoved = 0;
        int  widthsRefined  = 0;
        string? firstError  = null;
        var  perWidth = new List<List<ValueScanCandidate>>();
        int  limit    = DisplayLimit;
        double? tol   = Tolerance;
        bool cut      = false;

        foreach ((string id, string type, long count) in _multiSessions.ToArray())
        {
            ThrowIfReset(cts);   // the next game may use the same session ids
            CancellationToken stepCt = widthsRefined == 0 ? cts.Token : CancellationToken.None;
            stepCt.ThrowIfCancellationRequested();

            JsonElement? valEl = null, valToEl = null;
            if (rawVal is not null)
            {
                if (!TryFitWidth(type, rawVal, rawValTo, out JsonElement ve, out valToEl))
                {
                    // Ended below: until a width is refined the step can still be cancelled.
                    unfit.Add((id, type, count));
                    survivors.Add((id, type, count));
                    continue;
                }
                valEl = ve;
            }

            RefineValueScanResult r;
            try
            {
                r = await _backend.RefineValueScanAsync(id, refineType, valEl, valToEl, limit, tol, stepCt)
                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                firstError ??= $"{type}: {ex.Message}";
                survivors.Add((id, type, count));   // keep — transient failure
                continue;
            }

            if (!string.IsNullOrEmpty(r.Error))
            {
                // A reaped session is gone for good — drop it. Anything else is
                // (probably) recoverable, so keep it and note the first error.
                if (IsSessionGone(r.Error))
                    firstError ??= $"{type}: session expired";
                else { firstError ??= $"{type}: {r.Error}"; survivors.Add((id, type, count)); }
                continue;
            }

            widthsRefined++;
            totalRemaining += r.TotalCandidates;
            totalRemoved   += r.Removed;
            survivors.Add((id, type, r.TotalCandidates));
            cut |= r.TotalCandidates > r.Candidates.Count;
            foreach (ValueScanCandidate c in r.Candidates) seen.Add(c.Address);
            perWidth.Add(r.Candidates);
        }

        ThrowIfReset(cts);
        // A step that failed for every other width was not taken here either.
        if (widthsRefined == 0 && survivors.Count > unfit.Count) unfit.Clear();
        survivors.RemoveAll(unfit.Contains);
        totalRemoved += unfit.Sum(s => s.count);
        _multiSessions.Clear();
        _multiSessions.AddRange(survivors);
        NotifyMultiSessionChanged();
        foreach ((string id, _, _) in unfit)
        {
            try { await _backend.EndValueScanAsync(id, CancellationToken.None).ConfigureAwait(true); }
            catch { /* best-effort */ }
            ThrowIfReset(cts);
        }
        if (survivors.Count == 0)
        {
            ErrorMessage  = SessionExpiredMessage;
            StatusMessage = "Next Scan failed.";
            return;
        }
        Results.Clear();
        foreach (ValueScanCandidate c in ShareRows(perWidth, c => c.Address, limit))
            Results.Add(new ValueSearchRow(c));
        cut |= seen.Count > Results.Count;
        RefreshResultView();
        sw.Stop();

        if (firstError is not null)
            ErrorMessage = $"some widths errored (first: {firstError})";
        string shownNote = RefineShownNote(Results.Count, FilteredResults.Count, totalRemaining, cut);
        string unfitNote = unfit.Count == 0 ? string.Empty
            : $" {string.Join(", ", unfit.Select(s => s.type))}: dropped, no such value in this width.";
        StatusMessage =
            $"refined '{refineType}' across {widthsRefined} width(s) — "
            + $"{totalRemaining} remaining{shownNote}, removed {totalRemoved} this round "
            + $"({sw.ElapsedMilliseconds} ms).{unfitNote}";
    }

    // Live elapsed-time display while a scan is in flight. Real per-step
    // progress would need pipe-protocol changes (the request-response
    // pipe can't stream interim updates); for v1 just surface the wall
    // clock so the user knows the UI isn't frozen.
    private void StartElapsedTimer(string verb)
    {
        _elapsedStopwatch = Stopwatch.StartNew();
        StatusMessage = $"{verb}… 0.0 s";
        _elapsedTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _elapsedTimer.Tick -= OnElapsedTick;
        _elapsedTimer.Tag = verb;
        _elapsedTimer.Tick += OnElapsedTick;
        _elapsedTimer.Start();
    }

    private void StopElapsedTimer()
    {
        _elapsedTimer?.Stop();
        if (_elapsedTimer is not null) _elapsedTimer.Tick -= OnElapsedTick;
        _elapsedStopwatch = null;
    }

    private void OnElapsedTick(object? sender, EventArgs e)
    {
        if (sender is DispatcherTimer { Tag: string verb }) ShowElapsed(verb);
    }

    /// <summary>What a tick of the clock does; nothing once the clock was stopped.</summary>
    internal void ShowElapsed(string verb)
    {
        if (_elapsedStopwatch is null) return;
        StatusMessage = $"{verb}… {_elapsedStopwatch.Elapsed.TotalSeconds:F1} s";
    }

    [RelayCommand(CanExecute = nameof(CanEndSession))]
    public async Task EndSessionAsync()
    {
        if (!HasSession) return;
        await CloseAllSessionsAsync().ConfigureAwait(true);
        Results.Clear();
        FilteredResults.Clear();
        StatusMessage = "Session ended.";
        ErrorMessage  = null;
    }

    /// <summary>Cancel an in-flight scan. Two parts: cancel the UI-side awaits
    /// (which also stops the aggregate "all widths" fan-out from sending the next
    /// width) AND tell the DLL to abort the scan it's currently running — the
    /// in-flight RPC runs uncancellable on the wire, so the UI token alone won't
    /// stop the DLL; <c>cancelScan</c> arms the DLL's cooperative cancel.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelScan))]
    private async Task CancelScanAsync()
    {
        StatusMessage = "Cancelling…";
        _cts?.Cancel();
        await _backend.CancelScanAsync().ConfigureAwait(true);
    }
    private bool CanCancelScan() => IsBusy;

    public void Activate(ValueSearchRow row) => NavigateToInspectorRequested?.Invoke(row);
    public void RequestWriteValue(ValueSearchRow row) => WriteValueRequested?.Invoke(row);

    private bool CanFirstScan() => !IsBusy && !BulkBusyElsewhere && !string.IsNullOrWhiteSpace(ValueText);
    private bool CanNextScan()  => !IsBusy && !BulkBusyElsewhere && HasSession;

    /// <summary>True when ANOTHER bulk op (e.g. snapshot) holds the lane.
    /// Our own scan sets IsBusy, so this only greys us out for others'.</summary>
    private bool BulkBusyElsewhere => _bulkGate is not null && _bulkGate.IsBusy && _bulkLease is null;
    private bool CanEndSession() => !IsBusy && HasSession;
}

public sealed class ValueSearchRow
{
    public ValueSearchRow(ValueScanCandidate c)
    {
        Address       = c.Address;
        InstanceAddr  = c.InstanceAddr ?? string.Empty;
        Assembly      = c.Assembly     ?? string.Empty;
        Namespace     = c.Namespace    ?? string.Empty;
        Class         = c.Class        ?? string.Empty;
        Field         = c.Field        ?? string.Empty;
        FieldType     = c.FieldType    ?? string.Empty;
        FieldKind     = c.FieldKind    ?? string.Empty;
        FieldOffset   = c.FieldOffset  ?? 0;
        CurrentValue  = c.CurrentValue?.ToString() ?? string.Empty;
        ClassDisplay  = string.IsNullOrEmpty(Namespace) ? Class : $"{Namespace}.{Class}";
        OffsetLabel   = $"0x{FieldOffset:X}";
    }

    public string Address      { get; }
    public string InstanceAddr { get; }
    public string Assembly     { get; }
    public string Namespace    { get; }
    public string Class        { get; }
    public string ClassDisplay { get; }
    public string Field        { get; }
    public string FieldType    { get; }
    public string FieldKind    { get; }
    public long   FieldOffset  { get; }
    public string OffsetLabel  { get; }
    public string CurrentValue { get; }
}
