// PivotViewModel — Class Pivot tab.
//
// Drives the "Class Pivot" tab. Shares the Snapshot tab's envelope
// pool — exactly like SpcQueryViewModel — so the user takes / saves /
// loads snapshots once and three tabs (Snapshot diff / SPC / Pivot)
// all see the same set.
//
// What this tab answers that SPC can't: "for class C, group instances
// across N snapshots by a stable business key (e.g. _propertyID), and
// show how a value field (e.g. _value) trajectory looks for each key
// tuple". Sidesteps both cross-session and intra-session address
// drift — see docs/class-pivot.md for the full design.
//
// Stage 0 (class shortlist with stability metrics) and Stage 1 (auto-
// key discovery) help pick the class and the fields; both can also be
// typed by hand (FQN + comma-separated field names).
//
// Cross-session / cross-build banner is repurposed from SPC's
// "instance fields suppressed" wording — pivot is *built for* cross-
// session, so the same situation reads as "Cross-session pivot —
// keying by (k1, k2) sidesteps address drift" instead of a warning.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Services;

namespace UnityDumpUI.ViewModels;

public sealed partial class PivotViewModel : ObservableObject
{
    private readonly SnapshotViewModel _snapshot;
    private readonly FileLogger        _logger;

    public PivotViewModel(SnapshotViewModel snapshot, FileLogger logger)
    {
        _snapshot = snapshot;
        _logger   = logger;

        _snapshot.Snapshots.CollectionChanged += (_, _) =>
        {
            SyncSelectionRows();
            RunCommand.NotifyCanExecuteChanged();
            AnalyzeClassesCommand.NotifyCanExecuteChanged();
            ScoreFieldsCommand.NotifyCanExecuteChanged();
            ScoreElementFieldsCommand.NotifyCanExecuteChanged();
            FindByValueCommand.NotifyCanExecuteChanged();
            SuggestKeyAndRunCommand.NotifyCanExecuteChanged();
            RankLikelyGameStateCommand.NotifyCanExecuteChanged();
        };
        SyncSelectionRows();
        RunCommand.NotifyCanExecuteChanged();
        AnalyzeClassesCommand.NotifyCanExecuteChanged();
        ScoreFieldsCommand.NotifyCanExecuteChanged();
        ScoreElementFieldsCommand.NotifyCanExecuteChanged();
        FindByValueCommand.NotifyCanExecuteChanged();
        SuggestKeyAndRunCommand.NotifyCanExecuteChanged();
        RankLikelyGameStateCommand.NotifyCanExecuteChanged();

        _resultsOf = new SnapshotResult(snapshot, status =>
        {
            Results.Clear();
            ModeBanner = string.Empty;
            if (StatusMessage == status) StatusMessage = string.Empty;
        });
        _locatorOf = new SnapshotResult(snapshot, status =>
        {
            LocatorHits.Clear();
            SelectedLocatorHit = null;
            if (LocatorStatus == status) LocatorStatus = string.Empty;
        });
        _shortlistOf = new SnapshotResult(snapshot, status =>
        {
            _allShortlistRows = new();
            ClassShortlist.Clear();
            SelectedShortlistRow = null;
            if (ShortlistStatus == status) ShortlistStatus = string.Empty;
        });
        _interestOf = new SnapshotResult(snapshot, status =>
        {
            _allInterestRows = new();
            InterestRows.Clear();
            SelectedInterestRow = null;
            if (InterestStatus == status) InterestStatus = string.Empty;
        });
        // No new generation for the scores: one that is running reads other snapshots, or finds
        // out by itself that they went.
        _fieldScoresOf = new SnapshotResult(snapshot, status =>
        {
            ClearFieldScores();
            if (FieldScoreStatus == status) FieldScoreStatus = FieldScorePrompt;
        });
        _elementScoresOf = new SnapshotResult(snapshot, status =>
        {
            ClearElementScores();
            if (ElementFieldScoreStatus == status) ElementFieldScoreStatus = ElementFieldScorePrompt;
        });
    }

    private readonly SnapshotResult _resultsOf, _locatorOf, _shortlistOf, _interestOf, _fieldScoresOf, _elementScoresOf;

    /// <summary>Class FQNs seen across currently-hydrated snapshots.
    /// Populated by <see cref="RefreshKnownClassesAndFields"/> after
    /// every successful Run (so the autocomplete grows with each
    /// hydration). Empty until at least one snapshot is hydrated.</summary>
    public BulkObservableCollection<string> KnownClasses { get; } = new();

    /// <summary>Field names observed on instances of the currently-typed
    /// <see cref="ClassFqn"/>. Refreshed in two places — after Run (full
    /// re-scan) and on every ClassFqn / Snapshots change (best-effort
    /// scan of already-hydrated snaps). Drives the Key + Value field
    /// AutoCompleteBoxes.</summary>
    public ObservableCollection<string> KnownFieldNames { get; } = new();

    /// <summary>Snapshot-picker rows. Mirrors <see cref="SpcQueryViewModel.SelectionRows"/>
    /// shape but without per-snap predicates — pivot doesn't have them.</summary>
    public ObservableCollection<PivotSnapshotRow> SelectionRows { get; } = new();

    private List<PivotSnapshotRow> SelectedRows()
        => SelectionRows.Where(r => r.Include).ToList();

    // ── Stage 0: class shortlist ────────────────────────────────

    /// <summary>Assemblies seen across hydrated snapshots — drives the
    /// shortlist's assembly AutoCompleteBox so the user can narrow to
    /// e.g. "Assembly-CSharp" before analysing.</summary>
    public BulkObservableCollection<string> KnownAssemblies { get; } = new();

    /// <summary>Filtered shortlist shown in the Stage 0 DataGrid. The
    /// unfiltered set lives in <see cref="_allShortlistRows"/>; toggles
    /// rebuild this view without re-analysing.</summary>
    public ObservableCollection<ClassShortlistRow> ClassShortlist { get; } = new();

    private List<ClassShortlistRow> _allShortlistRows = new();

    /// <summary>Currently-selected shortlist row — drives the
    /// class-structure detail panel. Selecting a row repopulates
    /// <see cref="ShortlistFields"/> so the user reads the class's full
    /// field shape without switching <see cref="ClassFqn"/> + re-hydrating.</summary>
    [ObservableProperty] private ClassShortlistRow? _selectedShortlistRow;

    /// <summary>Full field list (name/type/kind) of
    /// <see cref="SelectedShortlistRow"/> — bound by the structure-browser
    /// detail grid. Empty when no row is selected.</summary>
    public ObservableCollection<ClassFieldInfo> ShortlistFields { get; } = new();

    /// <summary>Unfiltered field list of the selected shortlist row; the
    /// filtered view (<see cref="ShortlistFields"/>) is rebuilt from this.</summary>
    private List<ClassFieldInfo> _allShortlistFields = new();

    /// <summary>Case-insensitive substring filter on the field-structure
    /// detail grid (field name). Lets a wide class be narrowed quickly.</summary>
    [ObservableProperty] private string _shortlistFieldFilter = string.Empty;

    partial void OnSelectedShortlistRowChanged(ClassShortlistRow? value)
    {
        _allShortlistFields = value?.Fields?.ToList() ?? new List<ClassFieldInfo>();
        RebuildShortlistFieldsView();
    }

    partial void OnShortlistFieldFilterChanged(string value) => RebuildShortlistFieldsView();

    private void RebuildShortlistFieldsView()
    {
        string? filter = string.IsNullOrWhiteSpace(ShortlistFieldFilter) ? null : ShortlistFieldFilter.Trim();
        ShortlistFields.Clear();
        foreach (var f in _allShortlistFields)
        {
            if (filter is not null &&
                f.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            ShortlistFields.Add(f);
        }
    }

    /// <summary>Distinct classes pulled from the per-game DB metadata
    /// (no blob hydrate) — seeds the class / assembly autocomplete
    /// before any Analyze/Score/Run. Unioned with hydrated-snap classes
    /// in <see cref="RefreshKnownClassesAndFields"/>.</summary>
    private IReadOnlyList<PersistedClassRef> _persistedClasses = System.Array.Empty<PersistedClassRef>();

    /// <summary>Exact assembly to scope Analyze to. Empty = all.</summary>
    [ObservableProperty] private string _assemblyFilter = string.Empty;

    /// <summary>Show compiler-generated (<c>&lt;…&gt;</c>) classes in the
    /// shortlist. Off by default — they're rarely pivot targets.</summary>
    [ObservableProperty] private bool _shortlistShowSynthetic;

    /// <summary>Show classes that aren't present in every snapshot.
    /// Off by default — partial presence means instances appear/vanish
    /// between snaps, so the pivot can't line them all up.</summary>
    [ObservableProperty] private bool _shortlistShowPartial;

    [ObservableProperty] private string _shortlistStatus =
        "Pick snapshots, optionally set an assembly, press Analyze to score classes by stability.";

    /// <summary>Case-insensitive substring filter on the shortlist's
    /// class FQN. Lets the user narrow 500+ classes to the few they
    /// half-remember the name of.</summary>
    [ObservableProperty] private string _classNameFilter = string.Empty;

    partial void OnShortlistShowSyntheticChanged(bool value) => RebuildShortlistView();
    partial void OnShortlistShowPartialChanged(bool value)   => RebuildShortlistView();
    partial void OnClassNameFilterChanged(string value)      => RebuildShortlistView();

    // ── Stage 1: field key auto-discovery ───────────────────────

    /// <summary>Filtered scored-field list shown in the Stage 1 DataGrid.
    /// Unfiltered set in <see cref="_allFieldScores"/>.</summary>
    public ObservableCollection<FieldScore> FieldScores { get; } = new();

    private List<FieldScore> _allFieldScores = new();

    /// <summary>Substring filter on the scored-field list (field name).</summary>
    [ObservableProperty] private string _fieldScoreFilter = string.Empty;

    /// <summary>The greedy compound-key proposal rendered for the UI,
    /// e.g. "(_itemGroup, _property)". Empty until Score fields runs.</summary>
    [ObservableProperty] private string _suggestedKeyDisplay = string.Empty;

    /// <summary>Why the suggestion looks the way it does (unique vs
    /// lowest-collision). Shown next to the Apply button.</summary>
    [ObservableProperty] private string _suggestedKeyReason = string.Empty;

    private const string FieldScorePrompt =
        "Set a Class FQN (or pick one from the shortlist), then Score fields to rank key candidates.";
    [ObservableProperty] private string _fieldScoreStatus = FieldScorePrompt;

    private IReadOnlyList<string> _suggestedKey = System.Array.Empty<string>();

    partial void OnFieldScoreFilterChanged(string value) => RebuildFieldScoresView();

    /// <summary>Result rows from the last successful pivot. Each row
    /// carries a pre-rendered <see cref="PivotResultRow.TrajectoryDisplay"/>
    /// string the DataGrid shows directly — Avalonia 12 AOT bans
    /// reflection-based Binding paths, so we avoid building dynamic
    /// per-snap columns at runtime. The trajectory string keeps the
    /// per-snap "v0 → v1 → …" feel SPC users already know, and works
    /// for any (snap count, value field count) pair.</summary>
    public ObservableCollection<PivotResultRow> Results { get; } = new();

    [ObservableProperty] private string _statusMessage =
        "Type a class FQN, list key + value field name(s), pick 1+ snapshots, press Run.";
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private string _modeBanner   = string.Empty;

    /// <summary>
    /// Gate for the merged status / error / mode banner: ungated, it would
    /// hold ~27 px open with nothing to say.
    /// <para>
    /// It has to be an OR over all three, not a status-only gate: the
    /// "Pick at least 1 snapshot." preflight sets <see cref="ErrorMessage"/>
    /// and CLEARS <see cref="StatusMessage"/> at the same moment, so gating on
    /// status alone would hide that error entirely. XAML has no OR without a
    /// MultiBinding + converter, and this project stays converter-free for AOT.
    /// </para>
    /// </summary>
    public bool HasBanner =>
        !string.IsNullOrEmpty(StatusMessage) ||
        !string.IsNullOrEmpty(ErrorMessage)  ||
        !string.IsNullOrEmpty(ModeBanner);

    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasBanner));
    partial void OnErrorMessageChanged(string value)  => OnPropertyChanged(nameof(HasBanner));
    partial void OnModeBannerChanged(string value)    => OnPropertyChanged(nameof(HasBanner));
    // The engine compute runs off the UI thread (Task.Run), so
    // the UI stays responsive DURING a run, so a second click could start a
    // concurrent run that races on Results. Notify every gated command's
    // CanExecute when IsRunning flips so the buttons grey out while busy.
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeClassesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScoreFieldsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScoreElementFieldsCommand))]
    [NotifyCanExecuteChangedFor(nameof(FindByValueCommand))]
    [NotifyCanExecuteChangedFor(nameof(RankLikelyGameStateCommand))]
    [NotifyCanExecuteChangedFor(nameof(SuggestKeyAndRunCommand))]
    private bool   _isRunning;

    /// <summary>FQN of the class whose instances to pivot — typed by
    /// the user, suggestions from <see cref="KnownClasses"/>.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScoreFieldsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScoreElementFieldsCommand))]
    private string _classFqn = string.Empty;

    /// <summary>True when a class FQN is set — drives the "pick a class first"
    /// dependency hints + the Score-fields button enable state (Wave C).</summary>
    public bool HasClassFqn => !string.IsNullOrWhiteSpace(ClassFqn);

    /// <summary>Comma-separated key field names. Empty → preflight
    /// error. Compound key = multiple names.</summary>
    [ObservableProperty] private string _keyFieldsText = string.Empty;

    /// <summary>Comma-separated value field names. Empty → preflight
    /// error.</summary>
    [ObservableProperty] private string _valueFieldsText = string.Empty;

    /// <summary>Optional substring filter on the rendered key tuple
    /// (parts joined with ", "). Case-insensitive.</summary>
    [ObservableProperty] private string _keyFilter = string.Empty;

    partial void OnClassFqnChanged(string? oldValue, string newValue)
    {
        if (!SnapshotEnvelope.ClassFqnEquals(Trimmed(oldValue), Trimmed(newValue))) ForgetScores();
        RefreshKnownFieldNamesForClass();
        OnPropertyChanged(nameof(HasClassFqn));
    }

    private static string Trimmed(string? text) => (text ?? string.Empty).Trim();

    /// <summary>The class last loaded or found by a run, and its assembly where that is known:
    /// the same FQN can exist in several.</summary>
    private (string Fqn, string? Assembly) _knownClass = (string.Empty, null);

    /// <summary>Whether a class is another than the one the query is about. Text that is being
    /// typed counts as the class; with an emptied box it is still the last one.</summary>
    private bool IsAnotherClass(string fqn, string? assembly)
    {
        (string Fqn, string? Assembly) now = _knownClass;
        string typed = Trimmed(ClassFqn);
        if (typed.Length > 0 && !SnapshotEnvelope.ClassFqnEquals(typed, now.Fqn)) now = (typed, null);
        if (now.Fqn.Length == 0) return false;
        return !SnapshotEnvelope.ClassFqnEquals(now.Fqn, fqn)
            || (now.Assembly is not null && assembly is not null
                && !string.Equals(now.Assembly, assembly, StringComparison.Ordinal));
    }

    /// <summary>Makes a class the one to pivot, in instance mode. The fields, the key filter and
    /// the scores of another class go with it; those of the same class stay. Returns whether it
    /// was another.</summary>
    private bool LoadClass(string fqn, string? assembly)
    {
        assembly = string.IsNullOrWhiteSpace(assembly) ? null : assembly.Trim();
        fqn      = fqn.Trim();
        bool another = IsAnotherClass(fqn, assembly);
        if (another)
        {
            KeyFieldsText = ValueFieldsText = KeyFilter = string.Empty;
            ArrayFieldName = InnerKeyFieldsText = InnerValueFieldsText = string.Empty;
            ForgetScores();
        }
        if (another || !SnapshotEnvelope.ClassFqnEquals(_knownClass.Fqn, fqn)) _knownClass = (fqn, assembly);
        else if (assembly is not null) _knownClass.Assembly = assembly;
        ClassFqn       = fqn;
        AssemblyFilter = assembly ?? string.Empty;
        ArrayPivotMode = false;
        RefreshKnownFieldNamesForClass();
        return another;
    }

    // Scores that finish under another number than they started with belong to a query that is gone.
    private int _fieldScoresGen, _elementScoresGen;

    private void ForgetScores()
    {
        _fieldScoresGen++;
        ClearFieldScores();
        FieldScoreStatus = FieldScorePrompt;
        ForgetElementScores();
    }

    private void ClearFieldScores()
    {
        _allFieldScores = new();
        FieldScores.Clear();
        _suggestedKey       = System.Array.Empty<string>();
        SuggestedKeyDisplay = SuggestedKeyReason = string.Empty;
    }

    private void ForgetElementScores()
    {
        _elementScoresGen++;
        ClearElementScores();
        ElementFieldScoreStatus = ElementFieldScorePrompt;
    }

    private void ClearElementScores()
    {
        _allElementFieldScores = new();
        ElementFieldScores.Clear();
        _suggestedInnerKey       = System.Array.Empty<string>();
        SuggestedInnerKeyDisplay = SuggestedInnerKeyReason = string.Empty;
    }

    /// <summary>Score-fields needs a class chosen first (Wave C dependency
    /// gate). Combined with the snapshot/busy gate.</summary>
    private bool CanScoreFields() => CanRun() && HasClassFqn;

    /// <summary>Wave D — cross-tab handoff. Inspector / Browser / Snapshot
    /// right-click "Pivot this class" lands the class (+ assembly) here so the
    /// user never copies the FQN and pastes it back. Fills the query inputs;
    /// the user still picks snapshots + key/value (or opens "Pick key/value…").</summary>
    public void ReceiveClassHandoff(string? assembly, string? classFqn)
    {
        // A filter left from the previous class would keep this one from being found.
        if (!string.IsNullOrWhiteSpace(classFqn))      LoadClass(classFqn, assembly);
        else if (!string.IsNullOrWhiteSpace(assembly)) AssemblyFilter = assembly.Trim();
        ErrorMessage  = string.Empty;
        if (!string.IsNullOrWhiteSpace(ClassFqn))
            StatusMessage = $"Class set to '{ClassFqn}'. Pick snapshots + key/value in “Pivot query…”, " +
                            "or open “Pick key/value…” to rank fields.";
    }

    // ── Layer B: array inner-pivot ──────────────────────────────

    /// <summary>When on, Run pivots the ELEMENTS of <see cref="ArrayFieldName"/>
    /// (a reference-type array on the class) by an inner element field via
    /// <see cref="ArrayPivotEngine"/> instead of pivoting whole instances.
    /// Requires snapshots captured with Layer B (Snapshot tab → "Capture
    /// array element fields"); old snapshots produce 0 rows. Loading anything
    /// but an array element field turns it off: <see cref="ArrayFieldName"/>
    /// belongs to the class it was set for.</summary>
    [ObservableProperty] private bool _arrayPivotMode;

    /// <summary>Reference-array field on the class whose elements are
    /// pivoted (e.g. <c>_statAdditionData</c>). Suggestions from
    /// <see cref="KnownArrayFields"/>.</summary>
    [ObservableProperty] private string _arrayFieldName = string.Empty;

    /// <summary>Comma-separated element-key field names (fields INSIDE each
    /// array element, e.g. <c>_propertyID</c>). The owning-instance key
    /// reuses <see cref="KeyFieldsText"/> as the outer key (may be empty).</summary>
    [ObservableProperty] private string _innerKeyFieldsText = string.Empty;

    /// <summary>Comma-separated element-value field names (e.g.
    /// <c>_amount</c>).</summary>
    [ObservableProperty] private string _innerValueFieldsText = string.Empty;

    /// <summary>Reference-array field names observed on the typed class —
    /// drives the Array field AutoCompleteBox.</summary>
    public ObservableCollection<string> KnownArrayFields { get; } = new();

    /// <summary>Inner field names observed on captured elements of the
    /// typed <see cref="ArrayFieldName"/> — drives the inner key / value
    /// AutoCompleteBoxes. Empty until a Layer-B snapshot is hydrated.</summary>
    public ObservableCollection<string> KnownElementFieldNames { get; } = new();

    partial void OnArrayFieldNameChanged(string? oldValue, string newValue)
    {
        if (Trimmed(oldValue) != Trimmed(newValue)) ForgetElementScores();
        RefreshKnownElementFieldNames();
    }

    // ── Array element-field scored picker ───────────────────────

    /// <summary>Filtered scored-field list for the array element fields —
    /// Stage 1 ranking applied to the inner fields of <see cref="ArrayFieldName"/>'s
    /// captured elements (Layer B). Drives the element-field picker grid.</summary>
    public ObservableCollection<FieldScore> ElementFieldScores { get; } = new();

    private List<FieldScore> _allElementFieldScores = new();

    [ObservableProperty] private string _elementFieldScoreFilter = string.Empty;

    /// <summary>Greedy compound-key proposal for the INNER element key,
    /// e.g. "(_propertyID)". Empty until Score element fields runs.</summary>
    [ObservableProperty] private string _suggestedInnerKeyDisplay = string.Empty;
    [ObservableProperty] private string _suggestedInnerKeyReason  = string.Empty;

    private const string ElementFieldScorePrompt =
        "Set a Class FQN + Array field, then Score element fields to rank inner key candidates.";
    [ObservableProperty] private string _elementFieldScoreStatus = ElementFieldScorePrompt;

    private IReadOnlyList<string> _suggestedInnerKey = System.Array.Empty<string>();

    partial void OnElementFieldScoreFilterChanged(string value) => RebuildElementFieldScoresView();

    [RelayCommand(CanExecute = nameof(CanScoreFields))]
    public async Task ScoreElementFieldsAsync()
    {
        ErrorMessage = string.Empty;
        ElementFieldScoreStatus = string.Empty;
        var selected = SelectedRows();
        if (selected.Count == 0)
        {
            ErrorMessage = "Pick at least 1 snapshot.";
            return;
        }
        if (string.IsNullOrWhiteSpace(ClassFqn))
        {
            ErrorMessage = "Set a Class FQN first (type one, or pick it in “Browse classes…”).";
            return;
        }
        if (string.IsNullOrWhiteSpace(ArrayFieldName))
        {
            ErrorMessage = "Set an Array field first (the reference array whose elements to score, e.g. '_statAdditionData').";
            return;
        }
        // The boxes can change while the snapshots load.
        string fqn = ClassFqn.Trim(), asmFilter = Trimmed(AssemblyFilter), arrayField = ArrayFieldName.Trim();
        List<string> valueFields = SplitFieldList(InnerValueFieldsText);

        try
        {
            IsRunning = true;
            ElementFieldScoreStatus = $"Hydrating {selected.Count:N0} snapshot(s)…";

            using SnapshotLease lease = _snapshot.LeaseEnvelopes(selected.Select(r => r.Snapshot));

            int gen = _elementScoresGen;
            await lease.HydrateAsync().ConfigureAwait(true);
            if (gen != _elementScoresGen) return;

            RefreshKnownClassesAndFields();

            (string? assembly, string assemblyNote) = AssemblyOfClass(selected, fqn, asmFilter);
            if (string.IsNullOrEmpty(assembly))
            {
                ErrorMessage = $"Class '{fqn}' not found in any selected snapshot. Check the FQN (case-sensitive, must include the namespace).";
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            // Compute off the UI thread (the engine iterates every instance —
            // synchronous on the UI thread froze the app on large snapshots).
            var elemQuery = new KeyDiscoveryQuery
            {
                Snapshots  = selected.Select(r => r.Snapshot).ToList(),
                Assembly   = assembly!,
                ClassFqn   = fqn,
                ArrayField = arrayField,
                ExcludedKeyFields = valueFields,
            };
            (var result, string? noElements) = await Task.Run(() =>
            {
                var scored = KeyDiscoveryEngine.Run(elemQuery);
                return (scored, scored.Fields.Count > 0 ? null : ArrayPivotEngine.ExplainNoElements(
                    elemQuery.Snapshots, elemQuery.Assembly, elemQuery.ClassFqn, elemQuery.ArrayField!));
            }).ConfigureAwait(true);
            sw.Stop();
            if (gen != _elementScoresGen) return;

            _elementScoresOf.ShowOf(lease);
            _allElementFieldScores = result.Fields.ToList();
            RebuildElementFieldScoresView();

            _suggestedInnerKey       = result.SuggestedKey;
            SuggestedInnerKeyDisplay = result.SuggestedKey.Count > 0
                ? "(" + string.Join(", ", result.SuggestedKey) + ")"
                : "(none)";
            SuggestedInnerKeyReason  = result.SuggestedKeyReason;

            int evicted = lease.Release();

            ElementFieldScoreStatus = _elementScoresOf.Status = _allElementFieldScores.Count == 0
                ? $"No element fields scored. {noElements}{assemblyNote}"
                : $"Scored {_allElementFieldScores.Count:N0} element field(s) in {sw.ElapsedMilliseconds} ms. " +
                  $"Double-click → inner key; right-click → inner value. Suggested inner key: {SuggestedInnerKeyDisplay}.{assemblyNote}";
            _logger.Write(SnapshotStore.LogCategory,
                $"PivotElementKeyDiscovery: class={fqn} array={arrayField} fields={_allElementFieldScores.Count} suggested=[{string.Join(',', result.SuggestedKey)}] in {sw.ElapsedMilliseconds}ms evicted={evicted}");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            _logger.Write(SnapshotStore.LogCategory, $"PivotElementKeyDiscovery FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            if (ErrorMessage.Length > 0) ElementFieldScoreStatus = string.Empty;
        }
    }

    private void RebuildElementFieldScoresView()
    {
        string? filter = string.IsNullOrWhiteSpace(ElementFieldScoreFilter) ? null : ElementFieldScoreFilter.Trim();
        ElementFieldScores.Clear();
        foreach (var f in _allElementFieldScores)
        {
            if (filter is not null &&
                f.FieldName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            ElementFieldScores.Add(f);
        }
    }

    [RelayCommand]
    public void ApplySuggestedInnerKey()
    {
        if (_suggestedInnerKey.Count == 0) return;
        if (SuggestionHoldsAValueField(_suggestedInnerKey, InnerValueFieldsText, "Score element fields")) return;
        InnerKeyFieldsText = string.Join(", ", _suggestedInnerKey);
        StatusMessage = $"Inner key fields set to {string.Join(", ", _suggestedInnerKey)}.";
    }

    public void AddElementFieldToInnerKeys(FieldScore field)
    {
        if (field is null) return;
        InnerKeyFieldsText = AppendField(InnerKeyFieldsText, field.FieldName);
        StatusMessage = $"Added '{field.FieldName}' to inner key fields.";
    }

    public void AddElementFieldToInnerValues(FieldScore field)
    {
        if (field is null) return;
        InnerValueFieldsText = AppendField(InnerValueFieldsText, field.FieldName);
        StatusMessage = $"Added '{field.FieldName}' to inner value fields.";
    }

    // ── Value-driven class location (Find by value) ─────────────

    /// <summary>Delta mode (find a field whose value universe MOVED by a
    /// cross-snap delta) vs exact mode (find a field carrying a value).</summary>
    [ObservableProperty] private bool _locatorDeltaMode;

    /// <summary>The value to find in exact mode (as typed; matched against
    /// rendered + raw forms).</summary>
    [ObservableProperty] private string _locatorValue = string.Empty;

    /// <summary>Optional ± numeric tolerance (handles float jitter).</summary>
    [ObservableProperty] private string _locatorTolerance = string.Empty;

    /// <summary>Cross-snap change to find in delta mode, e.g. -750.</summary>
    [ObservableProperty] private string _locatorDelta = string.Empty;

    /// <summary>The two snapshots of delta mode, rows of <see cref="SelectionRows"/>. Null
    /// until the user picks one, and again when the picked one leaves the pool: a guess in
    /// its place would compare snapshots that nobody chose.</summary>
    [ObservableProperty] private PivotSnapshotRow? _locatorSnapA;
    [ObservableProperty] private PivotSnapshotRow? _locatorSnapB;

    [ObservableProperty] private bool _locatorIncludeArrays;
    [ObservableProperty] private bool _locatorNumericOnly;
    [ObservableProperty] private bool _locatorIncludeSynthetic;

    [ObservableProperty] private string _locatorStatus =
        "Type a value you can see in-game (exact), or switch to Delta to find a field that moved by Δ across two snaps. Then Find.";

    /// <summary>Ranked (class, field) candidates from the last Find.</summary>
    public ObservableCollection<ValueLocatorHit> LocatorHits { get; } = new();

    [ObservableProperty] private ValueLocatorHit? _selectedLocatorHit;

    [RelayCommand(CanExecute = nameof(CanRun))]
    public async Task FindByValueAsync()
    {
        ErrorMessage = string.Empty;
        LocatorStatus = string.Empty;
        LocatorHits.Clear();

        bool delta = LocatorDeltaMode;
        List<PivotSnapshotRow> rowsForHydrate;
        List<SnapshotEnvelope>  snaps;
        int snapA = -1, snapB = -1;
        TypedNumber deltaVal = default;

        if (delta)
        {
            var all = SelectionRows.ToList();   // capture order; delta picks 2 explicitly
            if (all.Count < 2) { ErrorMessage = "Delta mode needs at least 2 snapshots loaded."; return; }
            snapA = LocatorSnapA is { } a ? all.IndexOf(a) : -1;
            snapB = LocatorSnapB is { } b ? all.IndexOf(b) : -1;
            if (snapA < 0 || snapB < 0)
            { ErrorMessage = "Pick snapshot A and snapshot B for delta mode."; return; }
            if (snapA == snapB) { ErrorMessage = "Snapshot A and B must differ."; return; }
            if (!TypedNumber.TryParse(LocatorDelta, out deltaVal))
            { ErrorMessage = "Enter a numeric Delta (e.g. -750 or 1.5)."; return; }
            rowsForHydrate = new List<PivotSnapshotRow> { all[snapA], all[snapB] };
            snaps = all.Select(r => r.Snapshot).ToList();
        }
        else
        {
            var selected = SelectedRows();
            if (selected.Count == 0) { ErrorMessage = "Pick at least 1 snapshot."; return; }
            if (string.IsNullOrWhiteSpace(LocatorValue)) { ErrorMessage = "Enter a value to find."; return; }
            rowsForHydrate = selected;
            snaps = selected.Select(r => r.Snapshot).ToList();
        }

        double? tol = null;
        if (!string.IsNullOrWhiteSpace(LocatorTolerance))
        {
            if (!double.TryParse(LocatorTolerance, NumberStyles.Float, CultureInfo.InvariantCulture, out double tv)
                || !double.IsFinite(tv) || tv < 0)
            { ErrorMessage = "Enter a tolerance of 0 or more (e.g. 0.01), or leave it empty."; return; }
            tol = tv;
        }

        // Built before the load: the boxes stay editable during it.
        var locQuery = new ValueLocatorQuery
        {
            Snapshots            = snaps,
            AssemblyFilter       = string.IsNullOrWhiteSpace(AssemblyFilter) ? null : AssemblyFilter.Trim(),
            ExactValue           = delta ? null : LocatorValue.Trim(),
            NumericTolerance     = tol,
            SnapA                = delta ? snapA : (int?)null,
            SnapB                = delta ? snapB : (int?)null,
            Delta                = delta ? deltaVal : null,
            IncludeArrayElements = LocatorIncludeArrays,
            NumericOnly          = LocatorNumericOnly,
            IncludeSynthetic     = LocatorIncludeSynthetic,
        };

        try
        {
            IsRunning = true;
            LocatorStatus = "Hydrating…";

            using SnapshotLease lease = _snapshot.LeaseEnvelopes(rowsForHydrate.Select(r => r.Snapshot));
            await lease.HydrateAsync().ConfigureAwait(true);

            RefreshKnownClassesAndFields();

            var sw = Stopwatch.StartNew();
            // Off-thread compute (scans every field of every instance).
            var result = await Task.Run(() => SnapshotValueLocatorEngine.Run(locQuery)).ConfigureAwait(true);
            sw.Stop();

            _locatorOf.ShowOf(lease);
            foreach (var h in result.Hits) LocatorHits.Add(h);

            int evicted = lease.Release();
            string evictionNote = evicted > 0 ? $" — evicted {evicted:N0} hydrated-for-query envelope(s)" : string.Empty;

            LocatorStatus = _locatorOf.Status = $"{result.Summary} {sw.ElapsedMilliseconds} ms{evictionNote}. Double-tap a hit to load it into the pivot query.";
            _logger.Write(SnapshotStore.LogCategory,
                $"PivotLocator: mode={(delta ? "delta" : "exact")} asm='{locQuery.AssemblyFilter}' hits={result.Hits.Count} in {sw.ElapsedMilliseconds}ms evicted={evicted}");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            _logger.Write(SnapshotStore.LogCategory, $"PivotLocator FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            if (ErrorMessage.Length > 0) LocatorStatus = string.Empty;
        }
    }

    /// <summary>Handoff: load a locator hit into the pivot query. Instance
    /// hits fill ClassFqn + the value field; Layer B array-element hits
    /// (<c>arr[].inner</c>) switch to array mode + fill the inner value.</summary>
    public void UseLocatorHit(ValueLocatorHit hit)
    {
        if (hit is null) return;
        LoadClass(hit.ClassFqn, hit.Assembly);

        string field = hit.FieldName;
        if (hit.InArrayElement)
        {
            int sep = field.IndexOf("[].", StringComparison.Ordinal);
            if (sep >= 0)
            {
                string array = field.Substring(0, sep);
                if (Trimmed(ArrayFieldName) is { Length: > 0 } last && last != array)
                    InnerKeyFieldsText = InnerValueFieldsText = string.Empty;   // fields of the other array's elements
                ArrayPivotMode       = true;
                ArrayFieldName       = array;
                InnerValueFieldsText = AppendField(InnerValueFieldsText, field.Substring(sep + 3));
                StatusMessage = $"Loaded array hit {hit.ClassFqn}.{field}. Score element fields for an inner key, then Run.";
                return;
            }
            // Layer A primitive element (arr[]) — no inner-field pivot path.
            StatusMessage = $"Loaded {hit.ClassFqn}.{field} (primitive array element). Class set; pick key/value manually.";
            return;
        }
        ValueFieldsText = AppendField(ValueFieldsText, field);
        StatusMessage = $"Loaded {hit.ClassFqn}.{field} as a value field. Use 'Suggest key & run' or pick a key.";
    }

    /// <summary>One-click close-the-loop for an instance hit: score fields,
    /// apply the suggested key, run the pivot.</summary>
    // Re-entrancy guard: this command awaits the scoring, then the pivot run,
    // each of which toggles IsRunning false in its finally — so between the two
    // awaits IsRunning is briefly false and the gated buttons re-enable. Without
    // this flag a second click could interleave a duplicate run.
    private bool _suggestKeyAndRunActive;

    [RelayCommand(CanExecute = nameof(CanRun))]
    public async Task SuggestKeyAndRunAsync()
    {
        if (_suggestKeyAndRunActive) return;
        _suggestKeyAndRunActive = true;
        try
        {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        if (ArrayPivotMode)
        {
            ErrorMessage = "Suggest-key-and-run is for instance pivots; for array hits use 'Score element fields' + Run.";
            return;
        }
        if (string.IsNullOrWhiteSpace(ClassFqn))
        {
            ErrorMessage = "Set a Class FQN first (load a locator hit, or pick one from the shortlist).";
            return;
        }
        if (string.IsNullOrWhiteSpace(ValueFieldsText))
        {
            ErrorMessage = "Set at least one value field first (load a locator hit).";
            return;
        }

        // What is pivoted is what was on screen at the click; the boxes can change while the
        // snapshots load for the scoring.
        PivotInput input = InputOnScreen();
        List<PivotSnapshotRow> selected = SelectedRows();
        int gen = _fieldScoresGen;
        await ScoreFieldsAsync().ConfigureAwait(true);
        if (!string.IsNullOrEmpty(ErrorMessage)) return;
        if (gen != _fieldScoresGen)
        {
            ErrorMessage = "Another class was set during the scoring, so nothing was run. Press 'Suggest key & run' again for the one on screen.";
            return;
        }
        if (_suggestedKey.Count == 0)
        {
            ErrorMessage = "No key could be suggested — pick a key field manually, then Run.";
            return;
        }
        // Without the suggestion there is no run: one with the key that is in the box would
        // look like the one that was asked for.
        if (!TryApplySuggestedKey("Suggest key & run")) return;
        await RunPivotAsync(input with { KeyFields = KeyFieldsText }, selected).ConfigureAwait(true);
        }
        finally { _suggestKeyAndRunActive = false; }
    }

    // ── Unsupervised "likely game-state" ranking + preview ──────

    /// <summary>Ranked candidate classes (stable key + drifting value) —
    /// the filtered view. Unfiltered set in <see cref="_allInterestRows"/>.</summary>
    public ObservableCollection<ClassInterestRow> InterestRows { get; } = new();

    private List<ClassInterestRow> _allInterestRows = new();

    /// <summary>Case-insensitive substring filter on the ranked list
    /// (class FQN). Empty = show all.</summary>
    [ObservableProperty] private string _interestFilter = string.Empty;

    partial void OnInterestFilterChanged(string value) => RebuildInterestView();

    private void RebuildInterestView()
    {
        string? filter = string.IsNullOrWhiteSpace(InterestFilter) ? null : InterestFilter.Trim();
        InterestRows.Clear();
        foreach (var r in _allInterestRows)
        {
            if (filter is not null &&
                r.ClassFqn.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            InterestRows.Add(r);
        }
    }

    /// <summary>How many Stage-0 candidates Pass B scores. Cost gate.</summary>
    [ObservableProperty] private int _interestTopN = 40;

    [ObservableProperty] private string _interestStatus =
        "Rank the most likely game-state classes (stable identity + drifting value) and preview them. Most heuristic — when you know the value, use Find by value instead.";

    [ObservableProperty] private ClassInterestRow? _selectedInterestRow;

    /// <summary>Sample trajectory lines of <see cref="SelectedInterestRow"/>
    /// — pre-built during ranking, shown in the preview panel.</summary>
    public ObservableCollection<string> InterestPreview { get; } = new();

    partial void OnSelectedInterestRowChanged(ClassInterestRow? value)
    {
        InterestPreview.Clear();
        if (value is null) return;
        foreach (var line in value.Preview) InterestPreview.Add(line);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    public async Task RankLikelyGameStateAsync()
    {
        ErrorMessage = string.Empty;
        InterestStatus = string.Empty;
        var selected = SelectedRows();
        if (selected.Count == 0)
        {
            ErrorMessage = "Pick at least 1 snapshot.";
            return;
        }
        // The boxes can change while the snapshots load.
        string? interestAsmFilter = string.IsNullOrWhiteSpace(AssemblyFilter) ? null : AssemblyFilter.Trim();
        int interestTopN = Math.Max(1, InterestTopN);

        try
        {
            IsRunning = true;
            InterestStatus = $"Hydrating {selected.Count:N0} snapshot(s)…";

            using SnapshotLease lease = _snapshot.LeaseEnvelopes(selected.Select(r => r.Snapshot));
            await lease.HydrateAsync().ConfigureAwait(true);

            RefreshKnownClassesAndFields();

            var snaps = selected.Select(r => r.Snapshot).ToList();
            InterestStatus = $"Ranking the classes of {snaps.Count:N0} snapshot(s)… Large snapshots can take minutes.";
            var sw = Stopwatch.StartNew();

            // Pass A + B + preview all iterate every instance — run the whole
            // compute off the UI thread so the busy spinner can animate and the
            // app stays responsive on large snapshots.
            int candidateCount = 0;   // captured out of the lambda for the status line
            var rows = await Task.Run(() =>
            {
                // Pass A — shortlist → top-N clean candidates.
                var shortlist = ClassShortlistEngine.Run(new ClassShortlistQuery
                {
                    Snapshots      = snaps,
                    AssemblyFilter = interestAsmFilter,
                });
                var candidates = shortlist
                    .Where(c => !c.IsSynthetic && c.Presence == c.SnapCount && c.FieldCount >= 2)
                    .Take(interestTopN)
                    .Select(c => new ClassInterestCandidate { Assembly = c.Assembly, ClassFqn = c.ClassFqn })
                    .ToList();
                candidateCount = candidates.Count;

                // Pass B — interestingness scoring.
                var scored = ClassInterestEngine.Run(new ClassInterestQuery
                {
                    Snapshots = snaps, Candidates = candidates,
                });

                // Eager preview (while hydrated): top value field + key → 3 rows.
                foreach (var row in scored)
                {
                    row.Preview.Clear();
                    if (row.KeyFields.Count == 0 || row.TopValueFieldsList.Count == 0) continue;
                    try
                    {
                        var pr = PivotEngine.Run(new PivotQuery
                        {
                            Snapshots   = snaps,
                            Assembly    = row.Assembly,
                            ClassFqn    = row.ClassFqn,
                            KeyFields   = row.KeyFields.ToList(),
                            ValueFields = new List<string> { row.TopValueFieldsList[0] },
                        });
                        foreach (var m in pr.Take(3))
                        {
                            string traj = string.Join(" → ", m.Values[0].Select(s => s ?? "—"));
                            row.Preview.Add($"{string.Join(", ", m.KeyTuple)} : {traj}");
                        }
                    }
                    catch { /* preview is best-effort */ }
                }
                return scored;
            }).ConfigureAwait(true);
            sw.Stop();

            _interestOf.ShowOf(lease);
            _allInterestRows = rows.ToList();
            RebuildInterestView();

            int evicted = lease.Release();

            InterestStatus = _interestOf.Status =
                $"Ranked {rows.Count:N0} candidate class(es) in {sw.ElapsedMilliseconds} ms (from {candidateCount:N0} candidate classes). " +
                "Double-tap a row to load key+value; select a row to preview.";
            _logger.Write(SnapshotStore.LogCategory,
                $"PivotInterest: asm='{interestAsmFilter}' topN={interestTopN} candidates={candidateCount} → {rows.Count} ranked in {sw.ElapsedMilliseconds}ms evicted={evicted}");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            _logger.Write(SnapshotStore.LogCategory, $"PivotInterest FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            if (ErrorMessage.Length > 0) InterestStatus = string.Empty;
        }
    }

    /// <summary>Handoff: load a ranked row's class + suggested key + top
    /// value field into the pivot query.</summary>
    public void UseInterestRow(ClassInterestRow row)
    {
        if (row is null) return;
        bool hadNoClass = string.IsNullOrWhiteSpace(ClassFqn);
        if (LoadClass(row.ClassFqn, row.Assembly) || hadNoClass || row.KeyFields.Count > 0)
            KeyFieldsText = string.Join(", ", row.KeyFields);
        if (row.TopValueFieldsList.Count > 0)
            ValueFieldsText = AppendField(ValueFieldsText, row.TopValueFieldsList[0]);
        StatusMessage = $"Loaded {row.ClassFqn}: key {row.KeyDisplay}, value {(row.TopValueFieldsList.Count > 0 ? row.TopValueFieldsList[0] : "—")}. "
                      + (KeyFieldsText.Length > 0 ? "Run to confirm." : "Pick a key field, then Run.");
    }

    /// <summary>NavigateToInspector handoff — wired by MainWindow to
    /// the cross-tab navigation handler that switches to Inspector
    /// and seeds the address. Mirrors SpcQuery + Snapshot tab.</summary>
    public event EventHandler<string>? NavigateToInspectorRequested;

    public void RequestInspectInstance(PivotResultRow row, int snapIdx = -1)
    {
        if (row is null) return;
        string? addr = null;
        if (snapIdx >= 0 && snapIdx < row.AddressPerSnap.Count)
        {
            addr = row.AddressPerSnap[snapIdx];
        }
        if (string.IsNullOrEmpty(addr))
        {
            // Fall back to the latest snap that has an address.
            for (int i = row.AddressPerSnap.Count - 1; i >= 0; i--)
            {
                if (!string.IsNullOrEmpty(row.AddressPerSnap[i])) { addr = row.AddressPerSnap[i]; break; }
            }
        }
        if (string.IsNullOrEmpty(addr)) return;
        NavigateToInspectorRequested?.Invoke(this, addr!);
    }

    /// <summary>Clipboard hook installed by MainWindow — same pattern
    /// as SpcQuery. Receives a single string to copy.</summary>
    public Func<string, Task<bool>>? CopyToClipboardAsync { get; set; }

    [RelayCommand]
    public async Task CopyKeyTupleAsync(PivotResultRow? row)
    {
        if (row is null || CopyToClipboardAsync is null) return;
        StatusMessage = await CopyToClipboardAsync(row.KeyTupleDisplay).ConfigureAwait(true)
            ? $"Copied key tuple: {row.KeyTupleDisplay}"
            : ClipboardCopy.FailedText;
    }

    [RelayCommand]
    public async Task CopyValueSequenceAsync(PivotResultRow? row)
    {
        if (row is null || CopyToClipboardAsync is null) return;
        // For multi-value-field rows, flatten all value-field sequences
        // into one user-visible string. Per-field readability beats raw
        // tab-delimited dumps here — the user just wants "what trajectory
        // does this row show".
        var sb = new System.Text.StringBuilder();
        for (int v = 0; v < row.PerValueFieldSequences.Count; v++)
        {
            if (v > 0) sb.Append('\n');
            sb.Append(row.PerValueFieldSequences[v].FieldName).Append(": ");
            sb.Append(string.Join(" → ", row.PerValueFieldSequences[v].Values.Select(s => s ?? "—")));
        }
        StatusMessage = await CopyToClipboardAsync(sb.ToString()).ConfigureAwait(true)
            ? "Copied value sequence."
            : ClipboardCopy.FailedText;
    }

    [RelayCommand]
    public async Task CopyAddressLatestAsync(PivotResultRow? row)
    {
        if (row is null || CopyToClipboardAsync is null) return;
        for (int i = row.AddressPerSnap.Count - 1; i >= 0; i--)
        {
            var addr = row.AddressPerSnap[i];
            if (!string.IsNullOrEmpty(addr))
            {
                StatusMessage = await CopyToClipboardAsync(addr!).ConfigureAwait(true)
                    ? $"Copied instance address: {addr}"
                    : ClipboardCopy.FailedText;
                return;
            }
        }
        StatusMessage = "No instance address available for this row.";
    }

    /// <summary>Sync SelectionRows to the snapshot pool. Preserves the
    /// per-row Include toggle for rows that survive the resync.
    /// Capture-order sorted so the per-snap columns map left-to-right
    /// to the user's chronological mental model.</summary>
    private void SyncSelectionRows()
    {
        PivotSnapshotRow? snapA = LocatorSnapA, snapB = LocatorSnapB;
        var prevById = new Dictionary<SnapshotEnvelope, PivotSnapshotRow>();
        foreach (var r in SelectionRows) prevById[r.Snapshot] = r;

        var ordered = _snapshot.Snapshots
            .OrderBy(s => s.CapturedAtUtc, StringComparer.Ordinal)
            .ToList();

        SelectionRows.Clear();
        for (int i = 0; i < ordered.Count; i++)
        {
            var snap = ordered[i];
            if (prevById.TryGetValue(snap, out var prev))
            {
                prev.Index = i;
                SelectionRows.Add(prev);
            }
            else
            {
                SelectionRows.Add(new PivotSnapshotRow
                {
                    Snapshot = snap, Index = i,
                });
            }
        }
        // An open ComboBox writes null into its pick when the list is emptied above.
        LocatorSnapA = snapA is not null && SelectionRows.Contains(snapA) ? snapA : null;
        LocatorSnapB = snapB is not null && SelectionRows.Contains(snapB) ? snapB : null;
    }

    private const int kLargeNAdvisory = 5;

    // ── Stage 0: Analyze classes ───────────────────────────────────────

    [RelayCommand(CanExecute = nameof(CanRun))]
    public async Task AnalyzeClassesAsync()
    {
        ErrorMessage = string.Empty;
        ShortlistStatus = string.Empty;
        var selected = SelectedRows();
        if (selected.Count == 0)
        {
            ErrorMessage = "Pick at least 1 snapshot to analyze.";
            return;
        }
        // Taken now: the box can change while the snapshots load.
        string? asmFilter = string.IsNullOrWhiteSpace(AssemblyFilter) ? null : AssemblyFilter.Trim();

        try
        {
            IsRunning = true;
            ShortlistStatus = $"Hydrating {selected.Count:N0} snapshot(s)…";

            using SnapshotLease lease = _snapshot.LeaseEnvelopes(selected.Select(r => r.Snapshot));

            await lease.HydrateAsync().ConfigureAwait(true);

            RefreshKnownClassesAndFields();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var shortlistQuery = new ClassShortlistQuery
            {
                Snapshots      = selected.Select(r => r.Snapshot).ToList(),
                AssemblyFilter = asmFilter,
            };
            // Off-thread compute (iterates every class × instance).
            List<ClassShortlistRow> rows = await Task.Run(() => ClassShortlistEngine.Run(shortlistQuery)).ConfigureAwait(true);
            sw.Stop();

            _shortlistOf.ShowOf(lease);
            _allShortlistRows = rows;

            RebuildShortlistView();

            int evicted = lease.Release();

            int truncated = _allShortlistRows.Count(r => r.IsTruncated);
            string truncNote = truncated > 0
                ? $" ⚠ {truncated:N0} class(es) have uncaptured instances (snapshot budget)."
                : string.Empty;
            ShortlistStatus = _shortlistOf.Status =
                $"Analyzed {_allShortlistRows.Count:N0} class(es) in {sw.ElapsedMilliseconds} ms — " +
                $"{ClassShortlist.Count:N0} shown. Double-click a row to set Class FQN.{truncNote}";
            _logger.Write(SnapshotStore.LogCategory,
                $"PivotShortlist: snaps={selected.Count} asm='{asmFilter}' → {_allShortlistRows.Count} classes in {sw.ElapsedMilliseconds}ms evicted={evicted}");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            _logger.Write(SnapshotStore.LogCategory, $"PivotShortlist FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            if (ErrorMessage.Length > 0) ShortlistStatus = string.Empty;
        }
    }

    /// <summary>Re-apply the show/hide filters to <see cref="_allShortlistRows"/>
    /// → <see cref="ClassShortlist"/>. Default keeps full-presence,
    /// non-synthetic, field-rich classes (FieldCount ≥ 2).</summary>
    private void RebuildShortlistView()
    {
        string? nameFilter = string.IsNullOrWhiteSpace(ClassNameFilter) ? null : ClassNameFilter.Trim();
        ClassShortlist.Clear();
        foreach (var row in _allShortlistRows)
        {
            if (!ShortlistShowSynthetic && row.IsSynthetic) continue;
            if (!ShortlistShowPartial && row.Presence < row.SnapCount) continue;
            // Nothing to key+value on, unless the fields are only unknown.
            if (row.FieldCount < 2 && !row.IsTruncated) continue;
            if (nameFilter is not null &&
                row.ClassFqn.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            ClassShortlist.Add(row);
        }
    }

    // Column sort for the shortlist grid uses the shared AOT-safe
    // CustomSortComparer mechanism (DataGridSortComparers +
    // WireSortComparers in MainWindow.axaml.cs) — keeps the native arrow
    // glyph. The flat sort composes with the ClassNameFilter because the
    // DataGridCollectionView re-applies the active sort when the bound
    // collection rebuilds.

    /// <summary>Stage-0 → Stage-2 handoff: a double-clicked shortlist row
    /// fills <see cref="ClassFqn"/> + scopes the assembly filter, which
    /// decides between classes of the same name, then refreshes the
    /// field-name autocomplete for that class.</summary>
    public void UseShortlistRow(ClassShortlistRow row)
    {
        if (row is null) return;
        LoadClass(row.ClassFqn, row.Assembly);
        StatusMessage  = $"Class set to {row.ClassFqn} ({row.Assembly}). Now list key + value field name(s) and press Run.";
    }

    // ── Stage 1: Score fields ──────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(CanScoreFields))]
    public async Task ScoreFieldsAsync()
    {
        ErrorMessage = string.Empty;
        FieldScoreStatus = string.Empty;
        var selected = SelectedRows();
        if (selected.Count == 0)
        {
            ErrorMessage = "Pick at least 1 snapshot.";
            return;
        }
        if (string.IsNullOrWhiteSpace(ClassFqn))
        {
            ErrorMessage = "Set a Class FQN first (type one, or pick it in “Browse classes…”).";
            return;
        }
        // The boxes can change while the snapshots load.
        string fqn = ClassFqn.Trim(), asmFilter = Trimmed(AssemblyFilter);
        List<string> valueFields = SplitFieldList(ValueFieldsText);

        try
        {
            IsRunning = true;
            FieldScoreStatus = $"Hydrating {selected.Count:N0} snapshot(s)…";

            using SnapshotLease lease = _snapshot.LeaseEnvelopes(selected.Select(r => r.Snapshot));

            int gen = _fieldScoresGen;
            await lease.HydrateAsync().ConfigureAwait(true);
            if (gen != _fieldScoresGen) return;

            RefreshKnownClassesAndFields();

            (string? assembly, string assemblyNote) = AssemblyOfClass(selected, fqn, asmFilter);
            if (string.IsNullOrEmpty(assembly))
            {
                ErrorMessage = $"Class '{fqn}' not found in any selected snapshot. Check the FQN (case-sensitive, must include the namespace).";
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var fieldQuery = new KeyDiscoveryQuery
            {
                Snapshots = selected.Select(r => r.Snapshot).ToList(),
                Assembly  = assembly!,
                ClassFqn  = fqn,
                ExcludedKeyFields = valueFields,
            };
            // Off-thread compute (scores every field across all instances).
            var result = await Task.Run(() => KeyDiscoveryEngine.Run(fieldQuery)).ConfigureAwait(true);
            sw.Stop();
            if (gen != _fieldScoresGen) return;

            _fieldScoresOf.ShowOf(lease);
            _allFieldScores = result.Fields.ToList();
            RebuildFieldScoresView();

            _suggestedKey       = result.SuggestedKey;
            SuggestedKeyDisplay = result.SuggestedKey.Count > 0
                ? "(" + string.Join(", ", result.SuggestedKey) + ")"
                : "(none)";
            SuggestedKeyReason  = result.SuggestedKeyReason;

            int evicted = lease.Release();

            FieldScoreStatus = _fieldScoresOf.Status =
                $"Scored {_allFieldScores.Count:N0} field(s) in {sw.ElapsedMilliseconds} ms. " +
                $"Double-click a row to add it as a key; right-click for value. Suggested key: {SuggestedKeyDisplay}.{assemblyNote}";
            _logger.Write(SnapshotStore.LogCategory,
                $"PivotKeyDiscovery: class={fqn} fields={_allFieldScores.Count} suggested=[{string.Join(',', result.SuggestedKey)}] in {sw.ElapsedMilliseconds}ms evicted={evicted}");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            _logger.Write(SnapshotStore.LogCategory, $"PivotKeyDiscovery FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            if (ErrorMessage.Length > 0) FieldScoreStatus = string.Empty;
        }
    }

    private void RebuildFieldScoresView()
    {
        string? filter = string.IsNullOrWhiteSpace(FieldScoreFilter) ? null : FieldScoreFilter.Trim();
        FieldScores.Clear();
        foreach (var f in _allFieldScores)
        {
            if (filter is not null &&
                f.FieldName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            FieldScores.Add(f);
        }
    }

    // Field-score + results grids sort via the shared CustomSortComparer
    // mechanism (DataGridSortComparers + WireSortComparers) — see
    // MainWindow.axaml.cs. No ViewModel sort method needed.

    /// <summary>Fill <see cref="KeyFieldsText"/> with the greedy
    /// compound-key suggestion.</summary>
    [RelayCommand]
    public void ApplySuggestedKey() => TryApplySuggestedKey("Score fields");

    private bool TryApplySuggestedKey(string rescore)
    {
        if (_suggestedKey.Count == 0) return false;
        if (SuggestionHoldsAValueField(_suggestedKey, ValueFieldsText, rescore)) return false;
        KeyFieldsText = string.Join(", ", _suggestedKey);
        StatusMessage = $"Key fields set to {KeyFieldsText}.";
        return true;
    }

    /// <summary>A field picked as a value after the scoring can still be in the suggestion.
    /// Applying that would hide the changes of the value, so it is refused with a reason.</summary>
    private bool SuggestionHoldsAValueField(
        IReadOnlyList<string> suggestion, string valueFields, string rescore)
    {
        List<string> values = SplitFieldList(valueFields);
        string? clash = suggestion.FirstOrDefault(k => values.Any(v => KeyDiscoveryEngine.SameOrNested(k, v)));
        if (clash is null) return false;
        ErrorMessage = $"The suggested key holds '{clash}', which is a value field now. Press '{rescore}' again for a key without it.";
        return true;
    }

    /// <summary>Append a field to the Key fields list (dedup, comma
    /// separated). Wired to the Stage-1 grid's double-tap + context
    /// menu.</summary>
    public void AddFieldToKeys(FieldScore field)
    {
        if (field is not null) AppendKey(field.FieldName);
    }

    public void AddFieldToValues(FieldScore field)
    {
        if (field is not null) AppendValue(field.FieldName);
    }

    /// <summary>Add a field (by name — from the structure-browser
    /// detail panel's context menu) to the Key fields list. The panel shows the
    /// class of <see cref="SelectedShortlistRow"/>, so the query goes to that class.</summary>
    public void AddFieldNameToKeys(string name)
    {
        LoadShortlistSelection();
        AppendKey(name);
    }

    public void AddFieldNameToValues(string name)
    {
        LoadShortlistSelection();
        AppendValue(name);
    }

    private void LoadShortlistSelection()
    {
        if (SelectedShortlistRow is { } row
            && (string.IsNullOrWhiteSpace(ClassFqn) || IsAnotherClass(row.ClassFqn, row.Assembly)))
            LoadClass(row.ClassFqn, row.Assembly);
    }

    private string OfClass => HasClassFqn ? $" of {Trimmed(ClassFqn)}" : string.Empty;

    private void AppendKey(string name)
    {
        if (string.IsNullOrEmpty(name)) return;
        KeyFieldsText = AppendField(KeyFieldsText, name);
        StatusMessage = $"Added '{name}' to key fields{OfClass}.";
    }

    private void AppendValue(string name)
    {
        if (string.IsNullOrEmpty(name)) return;
        ValueFieldsText = AppendField(ValueFieldsText, name);
        StatusMessage = $"Added '{name}' to value fields{OfClass}.";
    }

    private static string AppendField(string existing, string name)
    {
        var parts = SplitFieldList(existing);
        if (parts.Any(p => string.Equals(p, name, StringComparison.Ordinal)))
            return existing;   // already present
        parts.Add(name);
        return string.Join(", ", parts);
    }

    /// <summary>The query a run was started with. Loading the snapshots takes a while, and the
    /// boxes can hold another class by then. Two of the same text are equal.</summary>
    private sealed record PivotInput(
        string ClassFqn, string Assembly, bool ArrayMode, string ArrayField,
        string KeyFields, string InnerKeyFields, string ValueFields, string KeyFilter);

    private PivotInput InputOnScreen() => new(
        Trimmed(ClassFqn), Trimmed(AssemblyFilter), ArrayPivotMode,
        ArrayPivotMode ? Trimmed(ArrayFieldName) : string.Empty,
        Trimmed(KeyFieldsText),
        ArrayPivotMode ? Trimmed(InnerKeyFieldsText) : string.Empty,
        Trimmed(ArrayPivotMode ? InnerValueFieldsText : ValueFieldsText),
        Trimmed(KeyFilter));

    [RelayCommand(CanExecute = nameof(CanRun))]
    public Task RunAsync() => RunPivotAsync(InputOnScreen(), SelectedRows());

    private async Task RunPivotAsync(PivotInput input, List<PivotSnapshotRow> selected)
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        if (selected.Count == 0)
        {
            ErrorMessage = "Pick at least 1 snapshot.";
            return;
        }
        if (input.ClassFqn.Length == 0)
        {
            ErrorMessage = "Class FQN is required (e.g. 'Mortal.Core.GameStat').";
            return;
        }
        // Mode-aware field lists. Instance mode keys on KeyFieldsText;
        // array mode reuses KeyFieldsText as the OUTER (owner-instance) key
        // (may be empty) and adds inner element key + value fields.
        var keyFields      = SplitFieldList(input.KeyFields);   // outer in array mode
        var innerKeyFields = new List<string>();
        var valueFields    = SplitFieldList(input.ValueFields);
        if (input.ArrayMode)
        {
            if (input.ArrayField.Length == 0)
            {
                ErrorMessage = "Array field is required for inner-pivot (e.g. '_statAdditionData').";
                return;
            }
            innerKeyFields = SplitFieldList(input.InnerKeyFields);
            if (innerKeyFields.Count == 0)
            {
                ErrorMessage = "List at least one inner key field — a field INSIDE the array element (e.g. '_propertyID').";
                return;
            }
            if (valueFields.Count == 0)
            {
                ErrorMessage = "List at least one inner value field — a field INSIDE the array element (e.g. '_amount').";
                return;
            }
        }
        else
        {
            if (keyFields.Count == 0)
            {
                ErrorMessage = "List at least one key field name (e.g. '_propertyID' or '_itemGroup, _propertyID').";
                return;
            }
            if (valueFields.Count == 0)
            {
                ErrorMessage = "List at least one value field name (e.g. '_value' or '_hp, _mp').";
                return;
            }
        }

        try
        {
            IsRunning = true;

            using SnapshotLease lease = _snapshot.LeaseEnvelopes(selected.Select(r => r.Snapshot));

            if (selected.Count > kLargeNAdvisory)
            {
                long estPerSnap = selected[0].Snapshot.EstimatedMemoryBytes;
                if (estPerSnap == 0)
                    estPerSnap = selected[0].Snapshot.PersistedBytes * 50;
                long total = estPerSnap * selected.Count;
                StatusMessage = $"Hydrating {selected.Count:N0} snapshots (~{FormatMb(total)} estimated peak RAM).";
            }

            await lease.HydrateAsync().ConfigureAwait(true);

            RefreshKnownClassesAndFields();

            string classFqnArg = input.ClassFqn;
            (string? assembly, string assemblyNote) = AssemblyOfClass(selected, classFqnArg, input.Assembly);
            if (string.IsNullOrEmpty(assembly))
            {
                ErrorMessage = $"Class '{classFqnArg}' not found in any selected snapshot. Check the FQN (it must include the namespace; case-sensitive).";
                return;
            }

            var snaps     = selected.Select(r => r.Snapshot).ToList();
            string? keyFilterArg = input.KeyFilter.Length == 0 ? null : input.KeyFilter;

            var sw = Stopwatch.StartNew();
            MissingFieldNames missing = await Task.Run(() => FindMissingFieldNames(
                InstancesOf(snaps, assembly!, classFqnArg), input.ArrayMode ? input.ArrayField : null,
                keyFields, innerKeyFields, valueFields)).ConfigureAwait(true);
            // Every row would have the key '(missing)', whatever the field holds.
            if (missing.AllOf(keyFields, innerKeyFields) is { } noKey)
            {
                ErrorMessage = $"No selected snapshot has {noKey} in an instance of '{classFqnArg}'. Check the key fields (case-sensitive).";
                return;
            }

            // Off-thread compute (groups every instance across all snapshots).
            List<PivotRow> matches;
            string noRowsNote = string.Empty;
            if (input.ArrayMode)
            {
                var apQuery = new ArrayPivotQuery
                {
                    Snapshots      = snaps,
                    Assembly       = assembly!,
                    ClassFqn       = classFqnArg,
                    ArrayField     = input.ArrayField,
                    OuterKeyFields = keyFields,        // the outer key (may be empty)
                    InnerKeyFields = innerKeyFields,
                    ValueFields    = valueFields,
                    KeyFilter      = keyFilterArg,
                };
                (matches, noRowsNote) = await Task.Run(() =>
                {
                    List<PivotRow> rows = ArrayPivotEngine.Run(apQuery);
                    if (rows.Count > 0) return (rows, string.Empty);
                    string why = ArrayPivotEngine.ExplainNoElements(snaps, assembly!, classFqnArg, apQuery.ArrayField)
                              ?? $"The key filter '{keyFilterArg}' matches none of the keys.";
                    return (rows, " " + why);
                }).ConfigureAwait(true);
            }
            else
            {
                var pQuery = new PivotQuery
                {
                    Snapshots   = snaps,
                    Assembly    = assembly!,
                    ClassFqn    = classFqnArg,
                    KeyFields   = keyFields,
                    ValueFields = valueFields,
                    KeyFilter   = keyFilterArg,
                };
                matches = await Task.Run(() => PivotEngine.Run(pQuery)).ConfigureAwait(true);
            }
            sw.Stop();

            // Build PivotResultRow per match — pre-render the trajectory
            // as a multi-line "fieldName: v0 → v1 → …" string. The
            // DataGrid's single Trajectory column binds directly to it
            // via CompiledBinding (AOT-safe). For the single-value-field
            // case the row reads like one SPC line; multi-value rows
            // get one line per value field stacked.
            int snapCount  = selected.Count;
            int valueCount = valueFields.Count;
            _resultsOf.ShowOf(lease);
            UpdateModeBanner(selected,
                input.ArrayMode ? keyFields.Concat(innerKeyFields).ToList() : keyFields);
            Results.Clear();
            foreach (var m in matches)
            {
                var perField = new List<PivotValueFieldSequence>(valueCount);
                var sb = new System.Text.StringBuilder();
                for (int v = 0; v < valueCount; v++)
                {
                    perField.Add(new PivotValueFieldSequence
                    {
                        FieldName = valueFields[v],
                        Values    = m.Values[v],
                    });
                    if (v > 0) sb.Append('\n');
                    if (valueCount > 1) sb.Append(valueFields[v]).Append(": ");
                    for (int s = 0; s < snapCount; s++)
                    {
                        if (s > 0) sb.Append(" → ");
                        sb.Append(m.Values[v][s] ?? "—");
                    }
                }
                Results.Add(new PivotResultRow
                {
                    KeyTupleDisplay        = string.Join(", ", m.KeyTuple),
                    KeyTuple               = m.KeyTuple,
                    TrajectoryDisplay      = sb.ToString(),
                    AddressPerSnap         = m.AddressPerSnap,
                    HasCollision           = m.HasCollision,
                    PerValueFieldSequences = perField,
                });
            }

            int evicted = lease.Release();
            string evictionNote = evicted > 0 ? $" — evicted {evicted:N0} hydrated-for-query envelope(s)" : string.Empty;

            int collisionCount = matches.Count(m => m.HasCollision);
            string collisionNote = collisionCount > 0 ? $", {collisionCount} with collisions" : string.Empty;
            string changedNote = input == InputOnScreen()
                ? string.Empty : " The query was changed meanwhile: press Run for the one on screen.";
            StatusMessage = _resultsOf.Status = $"Pivot of {classFqnArg} [{assembly}]: {matches.Count:N0} row(s){collisionNote} across {snapCount:N0} snapshot(s) in {sw.ElapsedMilliseconds} ms{evictionNote}.{missing.Note}{noRowsNote}{assemblyNote}{changedNote}";
            _logger.Write(SnapshotStore.LogCategory,
                $"Pivot: class={classFqnArg} asm='{assembly}' keys=[{string.Join(',', keyFields)}] vals=[{string.Join(',', valueFields)}] " +
                $"snaps={snapCount} → {matches.Count} rows ({collisionCount} collisions) in {sw.ElapsedMilliseconds}ms evicted={evicted}");
        }
        catch (ArgumentException ax)
        {
            ErrorMessage = ax.Message;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            _logger.Write(SnapshotStore.LogCategory, $"Pivot FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            // The run showed nothing, so the line is about the rows that are still there.
            if (ErrorMessage.Length > 0) StatusMessage = _resultsOf.Status ?? string.Empty;
        }
    }

    private bool CanRun() => !IsRunning && _snapshot.Snapshots.Count >= 1;

    private static List<string> SplitFieldList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        return raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .ToList();
    }

    /// <summary>The assembly of the class to pivot or score. The same FQN can exist in
    /// several (game DLLs + plugins): <paramref name="picked"/>, from the Assembly box, decides,
    /// otherwise the first that has the class, earliest snapshot first. The box also narrows the class
    /// list, so it can be left from another class; <c>Note</c> then says that it was passed
    /// over. Null when no selected snapshot has the class.</summary>
    private (string? Assembly, string Note) AssemblyOfClass(
        List<PivotSnapshotRow> selected, string fqn, string picked)
    {
        // A class loaded meanwhile stays the one that the query on screen is about.
        bool onScreen = Trimmed(AssemblyFilter) == picked && SnapshotEnvelope.ClassFqnEquals(Trimmed(ClassFqn), fqn);
        if (picked.Length > 0 && selected.Any(r => HasClass(r.Snapshot, picked, fqn)))
        {
            if (onScreen) _knownClass = (fqn, picked);
            return (picked, string.Empty);
        }
        string? found = selected.Select(r => ResolveAssemblyForClass(r.Snapshot, fqn))
                                .FirstOrDefault(a => !string.IsNullOrEmpty(a));
        if (found is not null && onScreen) _knownClass = (fqn, found);
        return (found, picked.Length > 0 && found is not null
            ? $" The class is not in '{picked}' (Assembly box); used the one in '{found}'."
            : string.Empty);
    }

    private static bool HasClass(SnapshotEnvelope env, string assembly, string fqn)
        => env.ClassesLoaded && env.Classes.Any(c =>
            string.Equals(c.Assembly, assembly, StringComparison.Ordinal)
            && SnapshotEnvelope.ClassFqnEquals(
                string.IsNullOrEmpty(c.Namespace) ? c.Name : $"{c.Namespace}.{c.Name}", fqn));

    private static IEnumerable<SnapshotInstanceEntry> InstancesOf(
        IEnumerable<SnapshotEnvelope> snaps, string assembly, string fqn)
        => snaps.SelectMany(s => s.Classes)
                .Where(c => string.Equals(c.Assembly, assembly, StringComparison.Ordinal)
                    && SnapshotEnvelope.ClassFqnEquals(
                        string.IsNullOrEmpty(c.Namespace) ? c.Name : $"{c.Namespace}.{c.Name}", fqn))
                .SelectMany(c => c.Instances ?? []);

    /// <summary>Field names of a query that no captured object has, by the box they are in.
    /// <c>InnerKeys</c> are looked for in the array elements, and so are <c>Values</c> of an
    /// array pivot.</summary>
    private sealed record MissingFieldNames(List<string> Keys, List<string> InnerKeys, List<string> Values)
    {
        /// <summary>The names of a key that has no field at all, or null.</summary>
        public string? AllOf(List<string> keys, List<string> innerKeys) =>
            Keys.Count > 0 && keys.All(Keys.Contains) ? $"the key field(s) {Quoted(Keys)}"
            : InnerKeys.Count > 0 && innerKeys.All(InnerKeys.Contains)
                ? $"the inner key field(s) {Quoted(InnerKeys)} in an array element" : null;

        /// <summary>A warning to go behind the result; empty when every name was found.</summary>
        public string Note
        {
            get
            {
                string[] parts = new[] { ("key", Keys), ("inner key", InnerKeys), ("value", Values) }
                    .Where(p => p.Item2.Count > 0).Select(p => $"{p.Item1} {Quoted(p.Item2)}").ToArray();
                return parts.Length == 0 ? string.Empty
                    : $" ⚠ No selected snapshot has these instance fields (case-sensitive): {string.Join("; ", parts)}.";
            }
        }

        private static string Quoted(List<string> names) => string.Join(", ", names.Select(n => $"'{n}'"));
    }

    private static MissingFieldNames FindMissingFieldNames(
        IEnumerable<SnapshotInstanceEntry> instances, string? arrayField,
        List<string> keys, List<string> innerKeys, List<string> values)
    {
        var owners = instances.Select(i => i.Fields);
        // An element without fields says nothing about what its class has.
        var elements = arrayField is null ? [] : owners
            .SelectMany(fs => fs.Find(f => f.Name == arrayField)?.ArrayElements?.Elements ?? [])
            .Where(el => el.Fields is { Count: > 0 }).Select(el => el.Fields!);
        return new MissingFieldNames(
            NamesInNone(owners, keys), NamesInNone(elements, innerKeys),
            NamesInNone(arrayField is null ? owners : elements, values));
    }

    /// <summary>Of <paramref name="names"/>, those that none of the objects has. Empty without an
    /// object to look in: nothing is known about the names then.</summary>
    private static List<string> NamesInNone(IEnumerable<List<SnapshotFieldEntry>> objects, List<string> names)
    {
        var open = names.Distinct(StringComparer.Ordinal).ToList();
        bool looked = false;
        foreach (List<SnapshotFieldEntry> fields in objects)
        {
            if (open.Count == 0) break;
            looked = true;
            open.RemoveAll(n => SnapshotEnvelope.ResolveDottedFieldValue(fields, n) is not null);
        }
        return looked ? open : [];
    }

    private static string? ResolveAssemblyForClass(SnapshotEnvelope env, string fqn)
    {
        if (!env.ClassesLoaded || env.Classes is null) return null;
        foreach (var c in env.Classes)
        {
            string cfqn = string.IsNullOrEmpty(c.Namespace) ? c.Name : $"{c.Namespace}.{c.Name}";
            if (SnapshotEnvelope.ClassFqnEquals(cfqn, fqn))
                return c.Assembly;
        }
        return null;
    }

    /// <summary>Rebuild the class + assembly autocomplete from the union
    /// of (a) the DB-seeded class list (<see cref="_persistedClasses"/>,
    /// available before any hydrate) and (b) any currently-hydrated
    /// snapshot's in-memory classes (which adds unsaved / fresh-capture
    /// classes the DB doesn't know yet), then refresh the field-name
    /// autocomplete for the typed class. Field names still require a
    /// hydrate — they live in the gzipped blob, not the metadata
    /// columns.</summary>
    private void RefreshKnownClassesAndFields()
    {
        var classSet = new HashSet<string>(StringComparer.Ordinal);
        var asmSet   = new HashSet<string>(StringComparer.Ordinal);

        foreach (var pc in _persistedClasses)
        {
            if (!string.IsNullOrEmpty(pc.ClassFqn)) classSet.Add(pc.ClassFqn);
            if (!string.IsNullOrEmpty(pc.Assembly)) asmSet.Add(pc.Assembly);
        }
        foreach (var env in _snapshot.Snapshots)
        {
            if (!env.ClassesLoaded || env.Classes is null) continue;
            foreach (var c in env.Classes)
            {
                string fqn = string.IsNullOrEmpty(c.Namespace) ? c.Name : $"{c.Namespace}.{c.Name}";
                classSet.Add(fqn);
                if (!string.IsNullOrEmpty(c.Assembly)) asmSet.Add(c.Assembly);
            }
        }

        // In one change each: the box filters its whole list again on every one.
        KnownClasses.ReplaceAll(classSet.OrderBy(s => s, StringComparer.Ordinal).ToList());
        KnownAssemblies.ReplaceAll(asmSet.OrderBy(s => s, StringComparer.Ordinal).ToList());

        RefreshKnownFieldNamesForClass();
    }

    /// <summary>Pull the distinct class / assembly list
    /// from the open per-game DB (no blob hydration) and refresh the
    /// autocomplete. Wired to run right after the DB opens on connect,
    /// so the Class FQN + Assembly boxes suggest names immediately —
    /// no "run something first to populate" chicken-and-egg.</summary>
    public async Task SeedKnownClassesFromDbAsync()
    {
        _persistedClasses = await _snapshot.GetPersistedClassesAsync().ConfigureAwait(true);
        RefreshKnownClassesAndFields();
    }

    private void RefreshKnownFieldNamesForClass()
    {
        var nameSet = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(ClassFqn))
        {
            foreach (var env in _snapshot.Snapshots)
            {
                if (!env.ClassesLoaded || env.Classes is null) continue;
                foreach (var c in env.Classes)
                {
                    string fqn = string.IsNullOrEmpty(c.Namespace) ? c.Name : $"{c.Namespace}.{c.Name}";
                    if (!SnapshotEnvelope.ClassFqnEquals(fqn, ClassFqn)) continue;
                    if (c.Instances is not null)
                    {
                        // EnumerateFlatFields also surfaces inline
                        // struct components (_position.x) as pickable fields.
                        foreach (var inst in c.Instances)
                            foreach (var (name, _) in SnapshotEnvelope.EnumerateFlatFields(inst.Fields))
                                if (!string.IsNullOrEmpty(name)) nameSet.Add(name);
                    }
                }
            }
        }
        KnownFieldNames.Clear();
        foreach (var n in nameSet.OrderBy(s => s, StringComparer.Ordinal))
            KnownFieldNames.Add(n);

        RefreshKnownArrayFields();
        RefreshKnownElementFieldNames();
    }

    /// <summary>Discover reference-type array field names on the typed
    /// class (fields whose <c>ArrayElements.IsPointer</c> is set) so the
    /// Array field AutoCompleteBox can suggest inner-pivot targets.</summary>
    private void RefreshKnownArrayFields()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(ClassFqn))
        {
            foreach (var c in EnumerateTypedClass())
                if (c.Instances is not null)
                    foreach (var inst in c.Instances)
                        foreach (var f in inst.Fields)
                            if (f.ArrayElements is { IsPointer: true } && !string.IsNullOrEmpty(f.Name))
                                set.Add(f.Name);
        }
        KnownArrayFields.Clear();
        foreach (var n in set.OrderBy(s => s, StringComparer.Ordinal))
            KnownArrayFields.Add(n);
    }

    /// <summary>Discover inner field names captured on the elements of the
    /// typed <see cref="ArrayFieldName"/> (Layer B) so the inner key /
    /// value AutoCompleteBoxes can suggest them.</summary>
    private void RefreshKnownElementFieldNames()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(ClassFqn) && !string.IsNullOrWhiteSpace(ArrayFieldName))
        {
            foreach (var c in EnumerateTypedClass())
                if (c.Instances is not null)
                    foreach (var inst in c.Instances)
                        foreach (var f in inst.Fields)
                        {
                            if (!string.Equals(f.Name, ArrayFieldName, StringComparison.Ordinal)) continue;
                            var els = f.ArrayElements?.Elements;
                            if (els is null) continue;
                            foreach (var el in els)
                                if (el.Fields is not null)
                                    foreach (var ef in el.Fields)
                                        if (!string.IsNullOrEmpty(ef.Name)) set.Add(ef.Name);
                        }
        }
        KnownElementFieldNames.Clear();
        foreach (var n in set.OrderBy(s => s, StringComparer.Ordinal))
            KnownElementFieldNames.Add(n);
    }

    /// <summary>Yield hydrated <see cref="SnapshotClassEntry"/> rows whose
    /// FQN matches the typed <see cref="ClassFqn"/> across all snapshots.</summary>
    private IEnumerable<SnapshotClassEntry> EnumerateTypedClass()
    {
        foreach (var env in _snapshot.Snapshots)
        {
            if (!env.ClassesLoaded || env.Classes is null) continue;
            foreach (var c in env.Classes)
            {
                string fqn = string.IsNullOrEmpty(c.Namespace) ? c.Name : $"{c.Namespace}.{c.Name}";
                if (SnapshotEnvelope.ClassFqnEquals(fqn, ClassFqn))
                    yield return c;
            }
        }
    }

    /// <summary>Compose the pivot-specific banner. Pivot is built for
    /// cross-session so the same "different session_id" situation
    /// that triggers an SPC warning is here a feature — the banner
    /// confirms what the user signed up for.</summary>
    private void UpdateModeBanner(IReadOnlyList<PivotSnapshotRow> selected, IReadOnlyList<string> keyFields)
    {
        if (selected.Count == 0) { ModeBanner = string.Empty; return; }
        var firstSession = selected[0].Snapshot.GameSessionId;
        bool buildMismatch = SnapshotEnvelope.SpanBuilds(selected.Select(r => r.Snapshot));
        bool sessionMismatch = selected.Skip(1)
            .Any(r => !string.Equals(r.Snapshot.GameSessionId, firstSession, StringComparison.Ordinal));

        string keyDisplay = "(" + string.Join(", ", keyFields) + ")";
        if (buildMismatch)
        {
            ModeBanner = $"⚠ Cross-build pivot — the selected snapshots are from different game versions. Key fields {keyDisplay} are verified at run-time but field offsets may have shifted; missing keys render as '(missing)'.";
        }
        else if (sessionMismatch)
        {
            ModeBanner = $"ℹ Cross-session pivot — keying by {keyDisplay} sidesteps address drift across game sessions. This is exactly what the Class Pivot tab is built for.";
        }
        else
        {
            ModeBanner = string.Empty;
        }
    }

    private static string FormatMb(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        if (bytes >= 1024L * 1024 * 1024)
        {
            double gb = bytes / (1024.0 * 1024.0 * 1024.0);
            return gb.ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        }
        double mb = bytes / (1024.0 * 1024.0);
        return mb.ToString("0", CultureInfo.InvariantCulture) + " MB";
    }
}

/// <summary>One row in the snapshot-picker grid. Mirrors
/// <see cref="SpcSnapshotRow"/> but without the per-snap predicate
/// fields — pivot doesn't have them.</summary>
public sealed class PivotSnapshotRow : SnapshotPickRow
{
}

/// <summary>One result row. Wraps a <see cref="PivotRow"/> with a
/// flat Cells[] array (so a DataGrid column at index
/// <c>v*snapCount + s</c> binds directly to the value-field /
/// snapshot pair).</summary>
public sealed class PivotResultRow
{
    public required string                          KeyTupleDisplay        { get; init; }
    public required IReadOnlyList<string>           KeyTuple               { get; init; }
    /// <summary>Pre-rendered "fieldName: v0 → v1 → …" string (multi-line
    /// when multiple value fields). Bound directly by the result
    /// DataGrid's Trajectory column — avoids Avalonia 12 AOT's
    /// reflection-Binding ban on dynamic column paths.</summary>
    public required string                          TrajectoryDisplay      { get; init; }
    public required IReadOnlyList<string?>          AddressPerSnap         { get; init; }
    public required bool                            HasCollision           { get; init; }
    public required IReadOnlyList<PivotValueFieldSequence> PerValueFieldSequences { get; init; }

    /// <summary>UI helper: a single chip-like cell that renders the
    /// collision flag — used by the DataGrid's first column. Empty
    /// string when no collision so cells look identical to non-
    /// collision rows.</summary>
    public string CollisionMarker => HasCollision ? "⚠" : string.Empty;
}

/// <summary>One value field's per-snap trajectory, kept alongside the
/// flat Cells[] for the Copy-value-sequence context-menu action.</summary>
public sealed class PivotValueFieldSequence
{
    public required string                FieldName { get; init; }
    public required IReadOnlyList<string?> Values   { get; init; }
}
