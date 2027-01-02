// SpcQueryViewModel — SPC Query tab.
//
// Drives the "SPC Query" tab. Snapshot pool is shared with the Snapshot
// tab (same SnapshotViewModel instance owns the underlying collection
// and per-game SQLite store); this VM just adds the per-snapshot
// predicate row + query-runner UI on top.
//
// Cross-session / cross-build auto-mode mirrors the Snapshot diff:
// when the selected snapshot set spans multiple game sessions,
// StaticsOnly is auto-enabled for that run (instance addresses don't align
// cross-session); when it spans multiple game builds, a yellow warning
// banner is shown and the user can still proceed (static offsets may
// have shifted).
//
// Every selected envelope is hydrated (EnsureLoadedAsync) before a run.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Services;

namespace UnityDumpUI.ViewModels;

public sealed partial class SpcQueryViewModel : ObservableObject
{
    private readonly SnapshotViewModel _snapshot;
    private readonly FileLogger        _logger;

    public SpcQueryViewModel(SnapshotViewModel snapshot, FileLogger logger)
    {
        _snapshot = snapshot;
        _logger   = logger;

        // Seed known-type list with the common managed primitives so the
        // Type-filter autocomplete is useful even before any snapshot is
        // hydrated. Augmented at hydrate time via RefreshKnownTypesAndClassesAsync.
        foreach (var t in CuratedSeedTypes) KnownTypes.Add(t);

        // Re-publish the snapshot pool so the SPC tab tracks adds/removes
        // from the Snapshot tab without separate plumbing. Two side-effects
        // on every change: re-sync SelectionRows + re-evaluate the CanExecute
        // of each command gated on the pool (default RelayCommand source-gen
        // only checks on its own property changes — we have to call
        // NotifyCanExecuteChanged when external state crosses the gate).
        _snapshot.Snapshots.CollectionChanged += (_, _) =>
        {
            SyncSelectionRows();
            RunCommand.NotifyCanExecuteChanged();
            RunGroupCommand.NotifyCanExecuteChanged();
        };
        SyncSelectionRows();
        RunCommand.NotifyCanExecuteChanged();

        _resultsOf = new SnapshotResult(snapshot, status =>
        {
            Results.ReplaceAll([]);
            ModeBanner = string.Empty;
            if (StatusMessage == status) StatusMessage = string.Empty;
        });
        _groupOf = new SnapshotResult(snapshot, status =>
        {
            _groupAll.Clear();
            GroupResults.Clear();
            SelectedGroupRow = null;
            if (StatusMessage == status) StatusMessage = string.Empty;
        });
    }

    private readonly SnapshotResult _resultsOf, _groupOf;

    /// <summary>Curated managed-primitive list used as the initial seed
    /// for <see cref="KnownTypes"/>. Covers ~95% of what an SPC user
    /// types when narrowing by Type — full set of integer widths +
    /// float / double / string / bool / Unity Vector / Color /
    /// Quaternion / GameObject / Transform.</summary>
    private static readonly string[] CuratedSeedTypes = new[]
    {
        "System.Boolean", "System.Byte", "System.SByte",
        "System.Int16", "System.UInt16",
        "System.Int32", "System.UInt32",
        "System.Int64", "System.UInt64",
        "System.Single", "System.Double",
        "System.String", "System.Char",
        "System.IntPtr", "System.UIntPtr",
        "UnityEngine.Vector2", "UnityEngine.Vector3", "UnityEngine.Vector4",
        "UnityEngine.Color", "UnityEngine.Quaternion",
        "UnityEngine.GameObject", "UnityEngine.Transform",
    };

    /// <summary>Types observed across currently-hydrated snapshots,
    /// merged with the curated seed. Drives the Type-filter
    /// AutoCompleteBox.</summary>
    public BulkObservableCollection<string> KnownTypes { get; } = new();

    /// <summary>Class FQNs observed across currently-hydrated snapshots.
    /// Empty until at least one snapshot is hydrated; AutoCompleteBox
    /// then suggests as the user types. Curated seed isn't useful here —
    /// class names are game-specific.</summary>
    public BulkObservableCollection<string> KnownClasses { get; } = new();

    /// <summary>Collect the type and class names of every loaded snapshot into
    /// <see cref="KnownTypes"/> + <see cref="KnownClasses"/>, so the autocomplete
    /// catches up to whatever is loaded.</summary>
    private async Task RefreshKnownTypesAndClassesAsync()
    {
        var loaded = _snapshot.Snapshots.Where(env => env.ClassesLoaded).Select(env => env.Classes).ToList();
        (List<string> types, List<string> classes) = await Task.Run(() => NamesIn(loaded)).ConfigureAwait(true);
        // In one change each: the box filters its whole list again on every one.
        KnownTypes.ReplaceAll(types);
        KnownClasses.ReplaceAll(classes);
    }

    // Off the UI thread: it reads every field of every instance. Sorted, so the
    // dropdown has an order the user can predict.
    private static (List<string> Types, List<string> Classes) NamesIn(List<List<SnapshotClassEntry>> snapshots)
    {
        var typeSet  = new HashSet<string>(CuratedSeedTypes, StringComparer.Ordinal);
        var classSet = new HashSet<string>(StringComparer.Ordinal);
        // Walk Classes directly (field types + class FQNs are
        // both there) instead of FieldIndex.Values — autocomplete must NOT
        // force-build every loaded snapshot's FieldIndex.
        foreach (var snapshot in snapshots)
        {
            foreach (var c in snapshot)
            {
                string fqn = string.IsNullOrEmpty(c.Namespace) ? c.Name : $"{c.Namespace}.{c.Name}";
                if (!string.IsNullOrEmpty(fqn)) classSet.Add(fqn);
                if (c.Statics is { } statics)
                    foreach (var f in statics)
                        if (!string.IsNullOrEmpty(f.Type)) typeSet.Add(f.Type);
                if (c.Instances is { } insts)
                    foreach (var inst in insts)
                        foreach (var f in inst.Fields)
                            if (!string.IsNullOrEmpty(f.Type)) typeSet.Add(f.Type);
            }
        }
        return (typeSet.OrderBy(s => s, StringComparer.Ordinal).ToList(),
                classSet.OrderBy(s => s, StringComparer.Ordinal).ToList());
    }

    /// <summary>Each row in the snapshot-picker list. Wraps an envelope
    /// with a per-VM Include toggle + per-snapshot predicate.</summary>
    public ObservableCollection<SpcSnapshotRow> SelectionRows { get; } = new();

    /// <summary>Snapshots currently checked in <see cref="SelectionRows"/>,
    /// re-evaluated lazily when Run fires.</summary>
    private List<SpcSnapshotRow> SelectedRows()
        => SelectionRows.Where(r => r.Include).ToList();

    /// <summary>Result rows from the last successful query.</summary>
    public BulkObservableCollection<SpcMatch> Results { get; } = new();

    /// <summary>Status text under the run button — query outcome,
    /// preflight warnings, or errors.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusStrip))]
    [NotifyPropertyChangedFor(nameof(HasGroupStatusStrip))]
    private string _statusMessage =
        "Pick 2+ snapshots, set per-snapshot predicates, press Run.";

    [ObservableProperty] private string _errorMessage = string.Empty;

    /// <summary>Banner copy describing cross-session / cross-build mode.
    /// Empty when all selected snapshots share session+build.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusStrip))]
    private string _modeBanner = string.Empty;

    /// <summary>The strip holds the progress bar and the banner too, so an empty status line
    /// must not hide it while one of them has something to say.</summary>
    public bool HasStatusStrip => HasGroupStatusStrip || ModeBanner.Length > 0;

    /// <summary>The strip of group mode, which has no banner.</summary>
    public bool HasGroupStatusStrip => IsRunning || StatusMessage.Length > 0;

    /// <summary>The user's choice while all snapshots share a session_id. A run across
    /// sessions ticks it, and the next run within one takes that tick off again.</summary>
    [ObservableProperty] private bool _staticsOnly;

    /// <summary>The tick in <see cref="StaticsOnly"/> is the program's, put there by
    /// <see cref="ApplyStaticsOnlyMode"/>.</summary>
    private bool _staticsOnlyIsAuto;

    // Any change is the user's, until ApplyStaticsOnlyMode claims its own.
    partial void OnStaticsOnlyChanged(bool value) => _staticsOnlyIsAuto = false;

    private void ApplyStaticsOnlyMode(bool crossSession)
    {
        if (crossSession && !StaticsOnly)
        {
            StaticsOnly = true;
            _staticsOnlyIsAuto = true;
        }
        else if (!crossSession && _staticsOnlyIsAuto)
        {
            StaticsOnly = false;
        }
    }

    [ObservableProperty] private bool _excludeSynthetic = true;
    [ObservableProperty] private bool _numericOnly      = true;

    [ObservableProperty] private string _classFilter = string.Empty;
    [ObservableProperty] private string _typeFilter  = string.Empty;

    // Engine compute runs off the UI thread (Task.Run), so disable
    // the Run button while a query is in flight to avoid a concurrent re-entry
    // that would race on Results.
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunGroupCommand))]
    [NotifyPropertyChangedFor(nameof(HasStatusStrip))]
    [NotifyPropertyChangedFor(nameof(HasGroupStatusStrip))]
    private bool _isRunning;

    /// <summary>Cross-tab handoff hook — wired by MainWindow code-behind
    /// the same way SnapshotViewModel.NavigateToInspectorRequested is.</summary>
    public event EventHandler<string>? NavigateToInspectorRequested;

    public void RequestInspectInstance(SpcMatch match)
    {
        if (match.IsStatic) return;
        NavigateToInspectorRequested?.Invoke(this, match.InstanceAddress);
    }

    /// <summary>Clipboard hook installed by MainWindow so
    /// Core stays platform-free. Receives a single string to copy.</summary>
    public Func<string, Task<bool>>? CopyToClipboardAsync { get; set; }

    [RelayCommand]
    public async Task CopyClassFieldAsync(SpcMatch match)
    {
        if (match is null || CopyToClipboardAsync is null) return;
        string text = $"{match.ClassFqn}.{match.FieldName}";
        StatusMessage = await CopyToClipboardAsync(text).ConfigureAwait(true)
            ? $"Copied: {text}"
            : ClipboardCopy.FailedText;
    }

    [RelayCommand]
    public async Task CopyInstanceAddressAsync(SpcMatch match)
    {
        if (match is null || CopyToClipboardAsync is null) return;
        if (string.IsNullOrEmpty(match.InstanceAddress))
        {
            StatusMessage = "Nothing copied: a static field has no instance address.";
            return;
        }
        StatusMessage = await CopyToClipboardAsync(match.InstanceAddress).ConfigureAwait(true)
            ? $"Copied instance address: {match.InstanceAddress}"
            : ClipboardCopy.FailedText;
    }

    [RelayCommand]
    public async Task CopyValueSequenceAsync(SpcMatch match)
    {
        if (match is null || CopyToClipboardAsync is null) return;
        string text = string.Join(" → ", match.ValueDisplays);
        StatusMessage = await CopyToClipboardAsync(text).ConfigureAwait(true)
            ? $"Copied value sequence: {text}"
            : ClipboardCopy.FailedText;
    }

    /// <summary>Sync SelectionRows to mirror the underlying snapshots
    /// pool. Preserves the per-row Predicate + Include flag when an
    /// envelope was already in the list. New rows default to
    /// PredicateKind=Any.</summary>
    private void SyncSelectionRows()
    {
        var snapById = new Dictionary<SnapshotEnvelope, SpcSnapshotRow>();
        foreach (var r in SelectionRows) snapById[r.Snapshot] = r;

        // Walk in capture-order (CapturedAtUtc ascending) so the
        // per-snapshot predicate chain matches the user's mental "snap1
        // → snap2 → snap3" timeline left-to-right.
        var ordered = _snapshot.Snapshots
            .OrderBy(s => s.CapturedAtUtc, StringComparer.Ordinal)
            .ToList();

        SelectionRows.Clear();
        for (int i = 0; i < ordered.Count; i++)
        {
            var snap = ordered[i];
            if (snapById.TryGetValue(snap, out var existing))
            {
                existing.Index = i;
                SelectionRows.Add(existing);
            }
            else
            {
                SelectionRows.Add(new SpcSnapshotRow
                {
                    Snapshot       = snap,
                    Index          = i,
                    PredicateKind  = SpcPredicateKind.Any,
                });
            }
        }
    }

    /// <summary>Threshold at which the run-status line emits a memory
    /// warning. Empirical: 5 × wide 活俠傳 snapshot (each ~100 MB
    /// FieldIndex) ≈ 500 MB during query. Above this, suggest the user
    /// narrows scope or splits the query.</summary>
    private const int kLargeNAdvisory = 5;

    [RelayCommand(CanExecute = nameof(CanRun))]
    public async Task RunAsync()
    {
        ErrorMessage = string.Empty;
        var selected = SelectedRows();
        if (selected.Count < 2)
        {
            ErrorMessage  = "Pick at least 2 snapshots.";
            StatusMessage = string.Empty;
            return;
        }
        if (selected[0].PredicateKind is
            SpcPredicateKind.Unchanged or SpcPredicateKind.Increased or
            SpcPredicateKind.Decreased or SpcPredicateKind.DeltaExact or
            SpcPredicateKind.DeltaRange)
        {
            ErrorMessage  = "First snapshot's predicate cannot be a relative kind (Unchanged / Increased / Decreased / Δ). Switch to Any or an absolute predicate (Exact / Range / NotEqual).";
            StatusMessage = string.Empty;
            return;
        }

        // Validate per-row operand presence BEFORE
        // running the engine. Without this guard, "Exact" with an empty
        // Operand field silently parses to null → engine never matches →
        // user sees "0 matches" and assumes no field hits, when in
        // reality they forgot to type the value. Same trap for NotEqual
        // / DeltaExact / Range / DeltaRange.
        var predicates = new List<SpcPredicate>(selected.Count);
        for (int i = 0; i < selected.Count; i++)
        {
            var row = selected[i];
            var pred = row.BuildPredicate();
            predicates.Add(pred);
            var k = pred.Kind;
            bool needsOperand =
                k is SpcPredicateKind.Exact
                  or SpcPredicateKind.NotEqual
                  or SpcPredicateKind.DeltaExact;
            bool needsAnyBound =
                k is SpcPredicateKind.Range
                  or SpcPredicateKind.DeltaRange;

            if (needsOperand && !pred.Operand.HasValue)
            {
                ErrorMessage  = $"Snapshot [{row.Index}] predicate '{k}' needs a numeric Operand value. Type one into the Operand cell (e.g. 10160) or change the predicate.";
                StatusMessage = string.Empty;
                return;
            }
            if (needsAnyBound && row.UnreadableBound() is { } bound)
            {
                ErrorMessage  = $"Snapshot [{row.Index}] predicate '{k}': {bound} is not a number. Type it like 10000 or -2.5, or leave the box empty for an open bound.";
                StatusMessage = string.Empty;
                return;
            }
            if (needsAnyBound && !pred.Operand.HasValue && !pred.Operand2.HasValue)
            {
                ErrorMessage  = $"Snapshot [{row.Index}] predicate '{k}' needs at least one of Operand or Operand 2 (otherwise it matches everything — pick 'Any' if that's what you meant).";
                StatusMessage = string.Empty;
                return;
            }
        }

        string? hydrating = null;
        try
        {
            IsRunning = true;

            bool anySessionMismatch = selected.Skip(1).Any(r =>
                !string.Equals(r.Snapshot.GameSessionId,
                               selected[0].Snapshot.GameSessionId,
                               StringComparison.Ordinal));
            ApplyStaticsOnlyMode(anySessionMismatch);

            // Before anything is waited for: the boxes can change while the snapshots load.
            var query = new SpcQuery
            {
                Snapshots        = selected.Select(r => r.Snapshot).ToList(),
                Predicates       = predicates,
                StaticsOnly      = StaticsOnly,
                ExcludeSynthetic = ExcludeSynthetic,
                NumericOnly      = NumericOnly,
                ClassFilter      = string.IsNullOrWhiteSpace(ClassFilter) ? null : ClassFilter.Trim(),
                TypeFilter       = string.IsNullOrWhiteSpace(TypeFilter)  ? null : TypeFilter.Trim(),
            };

            // What this run loads leaves memory with it; a snapshot that was loaded
            // before stays. There is no per-key streaming (RAM grows with N); the
            // advisory banner below warns when N grows.
            using SnapshotLease lease = _snapshot.LeaseEnvelopes(selected.Select(r => r.Snapshot));
            if (selected.Count > kLargeNAdvisory)
            {
                long estPerSnap = selected[0].Snapshot.EstimatedMemoryBytes;
                if (estPerSnap == 0)
                {
                    // Snap not loaded — rough fallback estimate using the
                    // persisted byte size × 50 (gzip ratio observed in
                    // 29c live-smoke).
                    estPerSnap = selected[0].Snapshot.PersistedBytes * 50;
                }
                long total = estPerSnap * selected.Count;
                StatusMessage = hydrating = $"Hydrating {selected.Count:N0} snapshots (~{FormatMb(total)} estimated peak RAM). Consider narrowing scope if memory pressure builds.";
            }

            // Hydrate all selected envelopes + build their FieldIndex
            // (SpcQueryEngine reads it, and it is lazy).
            await lease.HydrateAsync(withIndex: true).ConfigureAwait(true);

            // Refresh autocomplete pools now that more snapshots are
            // hydrated — picks up Type / Class names the user can then
            // narrow against on subsequent runs.
            await RefreshKnownTypesAndClassesAsync().ConfigureAwait(true);

            // Off the UI thread — the engine scans every field of every
            // instance across all selected snapshots, which would freeze
            // the app on large captures.
            var sw = Stopwatch.StartNew();
            var matches = await Task.Run(() => SpcQueryEngine.Run(query)).ConfigureAwait(true);
            sw.Stop();

            _resultsOf.ShowOf(lease);
            UpdateModeBanner(selected);
            // One Reset: predicate Any matches every field, and a grid laid out
            // again per added row hangs the window.
            Results.ReplaceAll(matches);

            int evicted = lease.Release();
            string evictionNote = evicted > 0
                ? $" — evicted {evicted:N0} hydrated-for-query envelope(s)"
                : string.Empty;

            StatusMessage = _resultsOf.Status = $"SPC: {matches.Count:N0} match(es) across {selected.Count:N0} snapshot(s) in {sw.ElapsedMilliseconds} ms{evictionNote}.";
            _logger.Write(SnapshotStore.LogCategory,
                $"SpcQuery: snaps={selected.Count} preds=[{string.Join(',', predicates.Select(p => p.Kind))}] " +
                $"staticsOnly={query.StaticsOnly} → {matches.Count} matches in {sw.ElapsedMilliseconds}ms evicted={evicted}");
        }
        catch (ArgumentException ax)
        {
            ErrorMessage = ax.Message;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            _logger.Write(SnapshotStore.LogCategory,
                $"SpcQuery FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            // The run showed nothing, so the line is about the rows that are still there.
            if (StatusMessage == hydrating) StatusMessage = _resultsOf.Status ?? string.Empty;
        }
    }

    private bool CanRun() => !IsRunning && _snapshot.Snapshots.Count >= 2;

    /// <summary>Compose <see cref="ModeBanner"/> for the user — explains
    /// what cross-session / cross-build auto-mode just did.</summary>
    private void UpdateModeBanner(IReadOnlyList<SpcSnapshotRow> selected)
    {
        if (selected.Count == 0) { ModeBanner = string.Empty; return; }
        var firstSession = selected[0].Snapshot.GameSessionId;
        bool buildMismatch = SnapshotEnvelope.SpanBuilds(selected.Select(r => r.Snapshot));
        bool sessionMismatch = selected.Skip(1)
            .Any(r => !string.Equals(r.Snapshot.GameSessionId, firstSession, StringComparison.Ordinal));

        if (buildMismatch)
        {
            ModeBanner = "⚠ Cross-build SPC query — the selected snapshots are from different game versions. Static field offsets may have shifted; result is best-effort only.";
        }
        else if (sessionMismatch)
        {
            ModeBanner = "ℹ Cross-session SPC query — selected snapshots span multiple game sessions. Statics-only has been auto-enabled (instance addresses don't survive game launches).";
        }
        else
        {
            ModeBanner = string.Empty;
        }
    }

    /// <summary>Helper for the per-row "set predicate" UI — picks the
    /// row's editable PredicateKind without typing too much XAML.</summary>
    public static IReadOnlyList<SpcPredicateKind> AllPredicateKinds { get; } =
        Enum.GetValues<SpcPredicateKind>();

    private static string FormatMb(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        if (bytes >= 1024L * 1024 * 1024)
        {
            double gb = bytes / (1024.0 * 1024.0 * 1024.0);
            return gb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        }
        double mb = bytes / (1024.0 * 1024.0);
        return mb.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
    }
}

/// <summary>One row in the snapshot-picker / predicate-editor grid.</summary>
public sealed partial class SpcSnapshotRow : SnapshotPickRow
{
    [ObservableProperty] private SpcPredicateKind _predicateKind;
    [ObservableProperty] private string _operandText  = string.Empty;
    [ObservableProperty] private string _operand2Text = string.Empty;

    /// <summary>Compose the actual <see cref="SpcPredicate"/> for the
    /// engine. Parses the operand text per predicate kind; invalid
    /// numeric input becomes <c>null</c> (engine treats as missing).</summary>
    public SpcPredicate BuildPredicate()
    {
        TryParseOperand(OperandText,  out TypedNumber? op);
        TryParseOperand(Operand2Text, out TypedNumber? op2);
        return new SpcPredicate
        {
            Kind     = PredicateKind,
            Operand  = op,
            Operand2 = op2,
        };
    }

    /// <summary>The operand box of a range that holds something other than a number, with its
    /// text; null when there is none. An empty box is an open bound, which the predicate cannot
    /// tell from an unreadable one.</summary>
    public string? UnreadableBound()
        => !TryParseOperand(OperandText, out _)  ? $"Operand '{OperandText}'"
         : !TryParseOperand(Operand2Text, out _) ? $"Operand 2 '{Operand2Text}'"
         : null;

    /// <summary>Reads an operand box: <paramref name="value"/> is null for an empty one. False
    /// when its text is not a finite number.</summary>
    internal static bool TryParseOperand(string? text, out TypedNumber? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!TypedNumber.TryParse(text, out TypedNumber number)) return false;
        value = number;
        return true;
    }
}
