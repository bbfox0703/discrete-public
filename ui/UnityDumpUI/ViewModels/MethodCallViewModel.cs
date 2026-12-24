// MethodCallViewModel.cs — method call dialog.
//
// Drives the MethodCallWindow modal. Wraps `callMethod` with one input row
// per declared parameter (typed by formal parameter type), validates user
// input client-side before sending, and renders the typed return value /
// captured managed exception / protocol error in a result panel.
//
// AOT-safe: CommunityToolkit.Mvvm source-gen, no reflection. Param-value
// JsonElement payloads are built via CallArgFactory which wraps the
// source-gen ProtocolJsonContext entries (kept internal to Core).

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;

namespace UnityDumpUI.ViewModels;

/// <summary>
/// Which kind of editor control to render in the
/// MethodCallWindow's Value column for a given parameter row.
/// </summary>
public enum MethodCallEditorKind
{
    /// <summary>Plain TextBox. Default for strings, floats, IntPtr / reference types.</summary>
    Text,
    /// <summary>NumericUpDown bounded to the param's signed integer range.</summary>
    NumericInt,
    /// <summary>NumericUpDown bounded to the param's unsigned integer range.</summary>
    NumericUInt,
    /// <summary>ComboBox seeded from <c>getEnumValues</c>.</summary>
    Enum,
    /// <summary>AutoCompleteBox suggesting "true"/"false" but accepting free text.</summary>
    Bool,
}

/// <summary>
/// One enum member rendered into the MethodCallWindow ComboBox. Carries
/// both the display label (member name plus decoded numeric value) and the
/// invariant-culture numeric string used as the wire <c>value</c>.
/// </summary>
public sealed class MethodCallEnumChoice
{
    public MethodCallEnumChoice(string name, string wireValue, string display)
    {
        Name      = name;
        WireValue = wireValue;
        Display   = display;
    }

    public string Name      { get; }
    public string WireValue { get; }
    public string Display   { get; }
}

public sealed partial class MethodCallViewModel : ObservableObject
{
    private readonly BackendAdapter _backend;
    private readonly FileLogger     _logger;
    private CancellationTokenSource? _callCts;

    public MethodCallViewModel(BackendAdapter backend, FileLogger logger,
                               string assembly, string @namespace, string className,
                               string methodName,
                               string signatureMatch,
                               string signatureDisplay,
                               IReadOnlyList<string> paramTypes,
                               IReadOnlyList<string> paramNames,
                               string returnType,
                               bool   isStatic,
                               string? defaultInstanceAddress = null)
    {
        _backend         = backend;
        _logger          = logger;
        PushGuard        = new CePushGuard(() => _aobMaker, backend);
        Assembly         = assembly;
        Namespace        = @namespace;
        ClassName        = className;
        MethodName       = methodName;
        SignatureMatch   = signatureMatch;
        SignatureDisplay = signatureDisplay;
        ReturnType       = returnType;
        IsStatic         = isStatic;
        InstanceAddress  = isStatic ? string.Empty : (defaultInstanceAddress ?? string.Empty);

        ClassDisplay = string.IsNullOrEmpty(@namespace)
            ? className
            : $"{@namespace}.{className}";
        MethodDisplay = $"{methodName}{signatureDisplay} -> {returnType}";

        for (int i = 0; i < paramTypes.Count; ++i)
        {
            string name = i < paramNames.Count ? paramNames[i] : string.Empty;
            Params.Add(new MethodCallParamRow(paramTypes[i], name));
        }
    }

    public string Assembly         { get; }
    public string Namespace        { get; }
    public string ClassName        { get; }
    public string MethodName       { get; }
    public string SignatureMatch   { get; }
    public string SignatureDisplay { get; }
    public string ReturnType       { get; }
    public bool   IsStatic         { get; }
    public string ClassDisplay     { get; }
    public string MethodDisplay    { get; }

    public ObservableCollection<MethodCallParamRow> Params { get; } = new();

    public bool HasParams   => Params.Count > 0;
    public bool HasNoParams => Params.Count == 0;

    /// <summary>
    /// Optional AOBMaker bridge. Wired post-construction
    /// from the spawning site (MethodOverloadsWindow / MainWindow code-
    /// behind) so the existing 2 ctor call sites don't need to change
    /// signature. Bridge no-ops cleanly when AOBMaker / CE aren't running.
    /// </summary>
    public IAobMakerBridge? AobMaker
    {
        get => _aobMaker;
        set
        {
            if (ReferenceEquals(_aobMaker, value)) return;
            _aobMaker = value;
            OnPropertyChanged(nameof(HasAobMaker));
            SendToCeTableCommand.NotifyCanExecuteChanged();
        }
    }
    private IAobMakerBridge? _aobMaker;

    /// <summary>Holds a push while CE is not on the connected game.</summary>
    public CePushGuard PushGuard { get; }

    /// <summary>
    /// True once <see cref="AobMaker"/> has been wired. The Send-to-CE
    /// button binds Visibility to this so the column header doesn't
    /// flicker on call sites that don't pass a bridge.
    /// </summary>
    public bool HasAobMaker => _aobMaker is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CallCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendToCeTableCommand))]
    private bool _isBusy;

    /// <summary>
    /// Optional managed-object pointer for instance dispatch. Hex string
    /// (`0x...`). Empty / null means "static call" — the DLL silently
    /// ignores the field on a static method, so the user can leave it
    /// blank either way.
    /// </summary>
    [ObservableProperty]
    private string _instanceAddress = string.Empty;

    /// <summary>
    /// When true, the call is queued onto the Unity
    /// main thread (via the runtime_invoke hook in MainThreadDispatcher);
    /// when false, it runs synchronously on the pipe worker thread.
    /// Default false: pure-managed methods (Math.Abs / String.Concat)
    /// are faster there.
    /// User flips on for Unity engine APIs that touch the scene graph.
    /// </summary>
    [ObservableProperty]
    private bool _runOnMainThread;

    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>
    /// Result panel state. Shown only after a call lands.
    /// </summary>
    [ObservableProperty] private bool    _hasResult;
    [ObservableProperty] private bool    _resultOk;
    [ObservableProperty] private string? _resultReturnType;
    [ObservableProperty] private string? _resultReturnValue;
    [ObservableProperty] private string? _resultException;
    [ObservableProperty] private string? _resultError;
    [ObservableProperty] private string? _resultNote;
    [ObservableProperty] private string? _resultElapsedLabel;

    [RelayCommand(CanExecute = nameof(CanCall))]
    public async Task CallAsync()
    {
        _callCts?.Cancel();
        _callCts = new CancellationTokenSource();
        var ct = _callCts.Token;

        // Reset result state up front so the panel doesn't show stale values
        // while the new call is in flight.
        HasResult         = false;
        ResultOk          = false;
        ResultReturnType  = null;
        ResultReturnValue = null;
        ResultException   = null;
        ResultError       = null;
        ResultNote        = null;
        ResultElapsedLabel = null;

        // Build the typed args list from the param rows. Per-row validation
        // surfaces a ResultError if any input fails to parse — we never ship
        // a half-built request to the DLL.
        var argsList = new List<CallArgRequest>(Params.Count);
        foreach (var p in Params)
        {
            if (!TryBuildArg(p, out var arg, out string err))
            {
                IsBusy      = false;
                HasResult   = true;
                ResultError = $"arg '{p.Name}' ({p.TypeName}): {err}";
                StatusMessage = "Argument parse failed.";
                return;
            }
            argsList.Add(arg);
        }

        IsBusy        = true;
        StatusMessage = "Calling…";
        try
        {
            string? instance = string.IsNullOrWhiteSpace(InstanceAddress)
                ? null
                : InstanceAddress.Trim();

            var result = await _backend.CallMethodAsync(
                Assembly, Namespace, ClassName, MethodName,
                argsList,
                signatureMatch: string.IsNullOrEmpty(SignatureMatch) ? null : SignatureMatch,
                instanceAddress: instance,
                mainThread: RunOnMainThread,
                ct: ct).ConfigureAwait(true);

            HasResult         = true;
            ResultReturnType  = result.ReturnType;
            ResultElapsedLabel = $"{result.ElapsedMs} ms";
            ResultNote        = result.Note;

            if (!string.IsNullOrEmpty(result.Error))
            {
                ResultOk      = false;
                ResultError   = result.Error;
                StatusMessage = $"Error: {result.Error}";
            }
            else if (!string.IsNullOrEmpty(result.Exception))
            {
                ResultOk         = false;
                ResultException  = result.Exception;
                ResultReturnValue = FormatJsonValue(result.ReturnValue);
                StatusMessage    = "Managed exception caught.";
            }
            else
            {
                ResultOk          = result.Ok;
                ResultReturnValue = FormatJsonValue(result.ReturnValue);
                StatusMessage     = result.Ok ? "OK." : "Call failed.";
            }
        }
        catch (OperationCanceledException) { /* superseded */ }
        catch (Exception ex)
        {
            HasResult     = true;
            ResultError   = $"{ex.GetType().Name}: {ex.Message}";
            StatusMessage = "Pipe / dispatch error.";
            _logger.Write(Constants.LogCategoryView,
                $"MethodCallViewModel: callMethod failed for {ClassDisplay}.{MethodName}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanCall() => !IsBusy;

    /// <summary>
    /// Async post-construction hook. Probes every parameter
    /// whose CLR type isn't a recognized primitive against <c>getEnumValues</c>
    /// so enum-typed params can flip from TextBox to ComboBox. Soft failures
    /// (class not found, class isn't an enum, Mono missing the required
    /// exports) are silent: the row stays on TextBox and the user can still
    /// type the integer value by hand.
    /// </summary>
    /// <remarks>
    /// Called from <c>MethodCallWindow.Opened</c> rather than the constructor
    /// because each probe is a pipe round-trip. Multiple probes run
    /// sequentially — typical call dialogs have ≤4 params, so the total cost
    /// is bounded.
    /// </remarks>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        foreach (var p in Params)
        {
            if (ct.IsCancellationRequested) return;
            if (p.EditorKind != MethodCallEditorKind.Text) continue;   // already typed
            if (IsKnownPrimitive(p.TypeName)) continue;
            if (string.IsNullOrEmpty(p.TypeName)) continue;

            // A type inside a constructed generic (`<…>`) is not looked up by that name.
            if (p.TypeName.Contains('<')) continue;
            // The lookup spells a nested type Outer/Inner.
            int nested = p.TypeName.IndexOfAny(new[] { '+', '/' });
            int dot = nested < 0 ? p.TypeName.LastIndexOf('.') : p.TypeName.LastIndexOf('.', nested);
            string typeNs   = dot >= 0 ? p.TypeName.Substring(0, dot) : string.Empty;
            string typeName = p.TypeName.Substring(dot + 1).Replace('+', '/');
            if (string.IsNullOrEmpty(typeName)) continue;

            if (await ProbeEnumAsync(p, typeNs, typeName, ct).ConfigureAwait(true) || nested >= 0) continue;

            // The runtimes write the class around a nested type like a namespace.
            int outer = typeNs.LastIndexOf('.');
            if (typeNs.Length > 0)
                await ProbeEnumAsync(p, outer >= 0 ? typeNs.Substring(0, outer) : string.Empty,
                                     $"{typeNs.Substring(outer + 1)}/{typeName}", ct).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Try a small set of likely assemblies for the enum's declaring class.
    /// Most game enums live in the same assembly as the method being called
    /// (e.g. Assembly-CSharp); Unity-namespaced enums almost always live in
    /// UnityEngine.CoreModule. Anything else is rare enough to leave as
    /// TextBox so we don't pay an O(N-assemblies) probe cost per param.
    /// </summary>
    /// <returns>Whether the game has a type of that name.</returns>
    private async Task<bool> ProbeEnumAsync(MethodCallParamRow row, string typeNs, string typeName,
                                      CancellationToken ct)
    {
        var candidates = new List<string>(2) { Assembly };
        if (typeNs.StartsWith("UnityEngine", StringComparison.Ordinal) &&
            !string.Equals(Assembly, "UnityEngine.CoreModule", StringComparison.Ordinal))
        {
            candidates.Add("UnityEngine.CoreModule");
        }

        foreach (string asm in candidates)
        {
            if (ct.IsCancellationRequested) return false;
            GetEnumValuesResult res;
            try
            {
                res = await _backend.GetEnumValuesAsync(asm, typeNs, typeName, ct)
                                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.Write(Constants.LogCategoryView,
                    $"MethodCallViewModel: getEnumValues({asm}, {typeNs}.{typeName}) failed: {ex.Message}");
                continue;
            }

            if (res.Parent is not null) row.NotAnEnum = true;   // named when the class is something else
            if (!string.IsNullOrEmpty(res.Error)) continue;
            if (res.Values is null || res.Values.Count == 0) continue;

            var choices = BuildEnumChoices(res.Values);
            if (choices.Count == 0) continue;
            row.ApplyEnumChoices(choices, res.UnderlyingType ?? "System.Int32");
            return true;
        }
        return row.NotAnEnum;
    }

    /// <summary>
    /// Convert wire <see cref="EnumValueEntry"/> rows into UI-side
    /// <see cref="MethodCallEnumChoice"/> objects. Skips entries the DLL
    /// flagged with <c>decode_error</c> — the underlying-type decoder
    /// already handled all standard widths so any decode-error here means
    /// the metadata blob was malformed.
    /// </summary>
    private static List<MethodCallEnumChoice> BuildEnumChoices(IReadOnlyList<EnumValueEntry> rows)
    {
        var choices = new List<MethodCallEnumChoice>(rows.Count);
        foreach (var e in rows)
        {
            if (!string.IsNullOrEmpty(e.DecodeError)) continue;
            if (e.Value is not JsonElement v) continue;
            string wire;
            switch (v.ValueKind)
            {
                case JsonValueKind.Number: wire = v.GetRawText(); break;
                case JsonValueKind.True:   wire = "true";          break;
                case JsonValueKind.False:  wire = "false";         break;
                default: continue;
            }
            string display = $"{e.Name} = {wire}";
            choices.Add(new MethodCallEnumChoice(e.Name, wire, display));
        }
        return choices;
    }

    /// <summary>
    /// True for primitive CLR types <see cref="TryBuildArg"/> already handles
    /// natively. Skips the <c>getEnumValues</c> probe for these — no
    /// point round-tripping the DLL for <c>System.Int32</c>.
    /// </summary>
    private static bool IsKnownPrimitive(string typeName) => typeName switch
    {
        "System.Boolean" or "System.Byte"   or "System.SByte"  or
        "System.Int16"   or "System.UInt16" or "System.Char"   or
        "System.Int32"   or "System.UInt32" or
        "System.Int64"   or "System.UInt64" or
        "System.Single"  or "System.Double" or
        "System.String"  or
        "System.IntPtr"  or "System.UIntPtr" => true,
        _ => false,
    };

    /// <summary>
    /// Push the current MethodCallWindow inputs to CE's
    /// address list as an AA-script entry. End-user ticks the entry
    /// (it unticks itself) to repeat the call. Generates the script via
    /// <see cref="CallMethodAaScriptGenerator"/> (which prepends the
    /// _G.discrete_bridgeLoaded guard so the entry aborts cleanly when
    /// the user hasn't loaded the bridge bootstrap yet).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSendToCeTable))]
    private async Task SendToCeTableAsync()
    {
        if (_aobMaker is null) return;

        // Snapshot the current row inputs into the generator's request
        // shape. We deliberately don't validate (e.g. via TryBuildArg)
        // — letting CE see what the user typed surfaces parse errors
        // in CE's lua console, which is the right place for them: the
        // "Send" path is for repeat-this-call workflows where the
        // user has typically already proven the inputs work via the
        // Call button.
        var args = new List<CallMethodArg>(Params.Count);
        foreach (var p in Params)
        {
            args.Add(new CallMethodArg
            {
                TypeName  = WireTypeName(p),
                ValueText = p.ValueText ?? string.Empty,
                IsNull    = p.IsNull,
                NotAnEnum = p.NotAnEnum,
            });
        }

        string? instance = IsStatic || string.IsNullOrWhiteSpace(InstanceAddress)
            ? null
            : InstanceAddress.Trim();
        string? sigMatch = string.IsNullOrEmpty(SignatureMatch) ? null : SignatureMatch;

        await PushToCeAsync(
            () => (CallMethodAaScriptGenerator.SuggestDescription(ClassName, MethodName, sigMatch),
                   CallMethodAaScriptGenerator.Build(
                       Assembly, Namespace, ClassName, MethodName,
                       signatureMatch:  sigMatch,
                       instanceAddress: instance,
                       args:            args))).ConfigureAwait(true);
    }

    private async Task PushToCeAsync(Func<(string Description, string Script)> build, bool anyway = false)
    {
        if (_aobMaker is null) return;
        IsBusy = true;
        StatusMessage = "Sending to CE…";
        try
        {
            (string desc, string script) = build();
            if (!anyway && !await PushGuard.AllowsAsync(() => PushToCeAsync(build, anyway: true), () => IsBusy)
                                           .ConfigureAwait(true))
            {
                StatusMessage = CePushGuard.HeldText;
                return;
            }

            // Embed the lua the generated AA self-loads, so the CT carries
            // its own dependency (action-driven — no global bridge inject of
            // every helper needed). Idempotent on the plugin side.
            AobMakerResult lua = await _aobMaker.InjectTableFileAsync(
                "unity_invoke.lua",
                UnityDumpUI.Core.Services.BridgeLuaResources.Read("unity_invoke.lua"))
                .ConfigureAwait(true);
            if (!lua.Ok)
            {
                StatusMessage = $"Couldn't embed unity_invoke.lua: {lua.DescribeFailure()}";
                return;
            }

            AobMakerResult sent = await _aobMaker.CreateAAScriptAsync(desc, script, autoActivate: false)
                                                 .ConfigureAwait(true);
            StatusMessage = sent.Ok
                ? $"Created '{desc}' in CE{(sent.Folder is null ? string.Empty : $" (folder '{sent.Folder}')")} — tick the entry to make the call again."
                : $"Send to CE: {sent.DescribeFailure()}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Send to CE failed: {ex.Message}";
            _logger.Write(Constants.LogCategoryView,
                $"MethodCallViewModel: SendToCeTable failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanSendToCeTable() => !IsBusy && _aobMaker is not null;

    /// <summary>
    /// The CLR type a row's value is sent as. An enum parameter's TypeName is the
    /// enum class, but the DLL expects its underlying integer type; every path that
    /// turns a row into an argument must go through here.
    /// </summary>
    internal static string WireTypeName(MethodCallParamRow p)
        => p.EditorKind == MethodCallEditorKind.Enum && !string.IsNullOrEmpty(p.EnumUnderlyingType)
            ? p.EnumUnderlyingType!
            : p.TypeName;

    /// <summary>
    /// Convert a single param row's user input into a typed
    /// <see cref="CallArgRequest"/>. Returns false on parse failure with the
    /// reason in <paramref name="err"/>. The wire `type` tags map exactly
    /// to the formal parameter type's CLR name; for primitive integers the
    /// short alias (`int32`, `float`, etc.) keeps the wire compact.
    /// Construction goes through <see cref="CallArgFactory"/> so the AOT
    /// source-gen JsonContext stays internal to Core.
    /// </summary>
    private static bool TryBuildArg(MethodCallParamRow p, out CallArgRequest arg, out string err)
    {
        arg = new CallArgRequest();
        err = string.Empty;

        if (p.IsNull)
        {
            arg = CallArgFactory.Null();
            return true;
        }

        string raw = p.ValueText ?? string.Empty;

        string typeName = WireTypeName(p);

        switch (typeName)
        {
        case "System.Boolean":
            if (!bool.TryParse(raw.Trim(), out bool bv))
            {
                err = "expected 'true' or 'false'";
                return false;
            }
            arg = CallArgFactory.Bool(bv);
            return true;

        case "System.Byte":   return TryUInt(raw, "byte",   byte.MaxValue,   out arg, out err);
        case "System.UInt16": return TryUInt(raw, "uint16", ushort.MaxValue, out arg, out err);
        case "System.UInt32": return TryUInt(raw, "uint32", uint.MaxValue,   out arg, out err);
        case "System.UInt64": return TryUInt(raw, "uint64", ulong.MaxValue,  out arg, out err);
        case "System.Char":   return TryChar(raw, out arg, out err);

        case "System.SByte":  return TryInt(raw, "sbyte", sbyte.MinValue, sbyte.MaxValue, out arg, out err);
        case "System.Int16":  return TryInt(raw, "int16", short.MinValue, short.MaxValue, out arg, out err);
        case "System.Int32":  return TryInt(raw, "int32", int.MinValue,   int.MaxValue,   out arg, out err);
        case "System.Int64":
            if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                               out long lv))
            {
                err = "expected integer";
                return false;
            }
            arg = CallArgFactory.Int("int64", lv);
            return true;

        case "System.Single":
        case "System.Double":
            if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                                 out double dv))
            {
                err = "expected floating-point number";
                return false;
            }
            arg = CallArgFactory.Float(typeName == "System.Single" ? "float" : "double", dv);
            return true;

        case "System.String":
            arg = CallArgFactory.String(raw);
            return true;

        case "System.IntPtr":
        case "System.UIntPtr":
            return TryAddress(raw, out arg, out err);
        }

        // Unknown / non-primitive formal type — accept hex address. This
        // covers reference-type params like `MyClass`, `string[]`, etc. —
        // the user typically gets the address from findInstances and
        // pastes it here. Empty input becomes a null reference, and a short
        // number is the value of an enum that could not be listed.
        if (string.IsNullOrWhiteSpace(raw))
        {
            arg = CallArgFactory.Null();
            return true;
        }
        if (!p.NotAnEnum && CallArgFactory.TryParseEnumNumber(p.TypeName, raw, out int number))
        {
            arg = CallArgFactory.Int("int32", number);
            return true;
        }
        return TryAddress(raw, out arg, out err);
    }

    private static bool TryInt(string raw, string typeTag, long min, long max,
                               out CallArgRequest arg, out string err)
    {
        arg = new CallArgRequest();
        err = string.Empty;
        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                           out long v))
        {
            err = "expected integer";
            return false;
        }
        if (v < min || v > max)
        {
            err = $"out of range [{min}, {max}]";
            return false;
        }
        arg = CallArgFactory.Int(typeTag, v);
        return true;
    }

    private static bool TryUInt(string raw, string typeTag, ulong max,
                                out CallArgRequest arg, out string err)
    {
        arg = new CallArgRequest();
        err = string.Empty;
        if (!ulong.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                            out ulong v))
        {
            err = "expected non-negative integer";
            return false;
        }
        if (v > max)
        {
            err = $"out of range [0, {max}]";
            return false;
        }
        arg = CallArgFactory.UInt(typeTag, v);
        return true;
    }

    private static bool TryChar(string raw, out CallArgRequest arg, out string err)
    {
        arg = new CallArgRequest();
        err = string.Empty;
        string s = raw ?? string.Empty;
        if (s.Length == 1)
        {
            arg = CallArgFactory.UInt("char", s[0]);
            return true;
        }
        // Accept a numeric code-unit too.
        if (ulong.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong v) &&
            v <= ushort.MaxValue)
        {
            arg = CallArgFactory.UInt("char", v);
            return true;
        }
        err = "expected single character or UTF-16 code unit";
        return false;
    }

    private static bool TryAddress(string raw, out CallArgRequest arg, out string err)
    {
        arg = new CallArgRequest();
        err = string.Empty;
        string s = (raw ?? string.Empty).Trim();
        if (s.Length == 0)
        {
            err = "expected hex address (0x...)";
            return false;
        }
        // Accept "0x..." or bare hex. The DLL's parseAddr tolerates both.
        arg = CallArgFactory.Address(s);
        return true;
    }

    /// <summary>
    /// Render the wire <c>returnValue</c> (a polymorphic JsonElement) into a
    /// string for the result panel. Caller already has the typed
    /// <c>returnType</c> available — this is purely display.
    /// </summary>
    private static string FormatJsonValue(JsonElement v)
    {
        return v.ValueKind switch
        {
            JsonValueKind.Undefined => string.Empty,
            JsonValueKind.Null      => "(null)",
            JsonValueKind.String    => v.GetString() ?? string.Empty,
            JsonValueKind.Number    => v.GetRawText(),
            JsonValueKind.True      => "true",
            JsonValueKind.False     => "false",
            _                       => v.GetRawText(),
        };
    }
}

/// <summary>
/// One parameter input row in the call-method dialog.
/// </summary>
public sealed partial class MethodCallParamRow : ObservableObject
{
    public MethodCallParamRow(string typeName, string name)
    {
        TypeName    = typeName;
        Name        = string.IsNullOrEmpty(name) ? "(unnamed)" : name;
        IsReference = !IsValueType(typeName);
        ValueText   = DefaultValueFor(typeName);

        // Pick the matching editor up front for primitive
        // integer types. Enum-typed params start out as Text; the VM's
        // async enum probe flips them to Enum once getEnumValues lands.
        (NumericMinimum, NumericMaximum, EditorKind) = NumericRangeFor(typeName);
        if (EditorKind is MethodCallEditorKind.NumericInt
                       or MethodCallEditorKind.NumericUInt
            && decimal.TryParse(ValueText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                                out decimal seed))
        {
            _numericValue = seed;
        }
    }

    public string TypeName    { get; }
    public string Name        { get; }
    /// <summary>True for reference-type params — the "null" checkbox is enabled.</summary>
    public bool   IsReference { get; }
    /// <summary>The game was asked, and the type is not an enum.</summary>
    public bool   NotAnEnum   { get; set; }

    [ObservableProperty]
    private string _valueText = string.Empty;

    /// <summary>
    /// "Pass null" checkbox state. Only enabled for reference-type params
    /// (and IntPtr / UIntPtr, which accept a 0-valued address). When checked
    /// the <see cref="ValueText"/> input is dimmed and ignored on Call.
    /// </summary>
    [ObservableProperty]
    private bool _isNull;

    // ---- Smart-typed editor wiring -----------------------------

    /// <summary>Which control to render in the Value column for this row.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditorText))]
    [NotifyPropertyChangedFor(nameof(IsEditorNumeric))]
    [NotifyPropertyChangedFor(nameof(IsEditorEnum))]
    [NotifyPropertyChangedFor(nameof(IsEditorBool))]
    private MethodCallEditorKind _editorKind;

    public bool IsEditorText    => EditorKind == MethodCallEditorKind.Text;
    public bool IsEditorNumeric => EditorKind is MethodCallEditorKind.NumericInt
                                              or MethodCallEditorKind.NumericUInt;
    public bool IsEditorEnum    => EditorKind == MethodCallEditorKind.Enum;
    public bool IsEditorBool    => EditorKind == MethodCallEditorKind.Bool;

    /// <summary>
    /// Suggestion list bound to the Boolean
    /// AutoCompleteBox's <c>ItemsSource</c>. Two entries so the dropdown
    /// surfaces the common values, but the user can still type any text
    /// the existing <c>bool.TryParse</c> path accepts (case-insensitive
    /// "True"/"False", surrounding whitespace).
    /// </summary>
    public static IReadOnlyList<string> BoolSuggestions { get; } = new[] { "true", "false" };

    public decimal NumericMinimum { get; }
    public decimal NumericMaximum { get; }

    /// <summary>
    /// Two-way binding target for <c>NumericUpDown.Value</c>. Setter syncs the
    /// invariant-culture text representation into <see cref="ValueText"/> so
    /// the existing wire serializer keeps working unchanged.
    /// </summary>
    [ObservableProperty]
    private decimal? _numericValue;

    partial void OnNumericValueChanged(decimal? value)
    {
        // An emptied box is no number: ValueText is what gets sent.
        ValueText = value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>
    /// The enum's underlying integer CLR type (e.g. <c>System.Int32</c>).
    /// Populated by <see cref="MethodCallViewModel.InitializeAsync"/> after a
    /// successful <c>getEnumValues</c> probe; <see cref="MethodCallViewModel.TryBuildArg"/>
    /// re-routes the wire <c>type</c> tag through this so the DLL receives a
    /// known primitive tag instead of the CLR enum class name.
    /// </summary>
    public string? EnumUnderlyingType { get; private set; }

    public ObservableCollection<MethodCallEnumChoice> EnumChoices { get; } = new();

    /// <summary>
    /// Two-way binding target for <c>ComboBox.SelectedItem</c>. Setter syncs
    /// <see cref="ValueText"/> to the chosen member's wire value (the
    /// underlying integer rendered as invariant-culture text).
    /// </summary>
    [ObservableProperty]
    private MethodCallEnumChoice? _selectedEnumChoice;

    partial void OnSelectedEnumChoiceChanged(MethodCallEnumChoice? value)
    {
        if (value is not null) ValueText = value.WireValue;
    }

    /// <summary>
    /// Replace the row's enum choice list. No-ops if <paramref name="choices"/>
    /// is empty (leaves the row as the existing TextBox editor). Picks the
    /// first member as the initial selection so the wire <see cref="ValueText"/>
    /// has a defined value before the user clicks Call.
    /// </summary>
    public void ApplyEnumChoices(IReadOnlyList<MethodCallEnumChoice> choices,
                                 string underlyingType)
    {
        if (choices.Count == 0) return;
        EnumUnderlyingType = underlyingType;
        EnumChoices.Clear();
        foreach (var c in choices) EnumChoices.Add(c);
        // Prefer a choice whose wire value matches what's currently in
        // ValueText (e.g. "0") so the seeded default lines up with a real
        // enum member when one exists.
        var match = EnumChoices.FirstOrDefault(c => c.WireValue == ValueText);
        SelectedEnumChoice = match ?? EnumChoices[0];
        EditorKind         = MethodCallEditorKind.Enum;
    }

    private static bool IsValueType(string typeName) => typeName switch
    {
        "System.Boolean" or "System.Byte"   or "System.SByte"  or
        "System.Int16"   or "System.UInt16" or "System.Char"   or
        "System.Int32"   or "System.UInt32" or
        "System.Int64"   or "System.UInt64" or
        "System.Single"  or "System.Double" or
        "System.IntPtr"  or "System.UIntPtr" => true,
        _ => false,
    };

    private static string DefaultValueFor(string typeName) => typeName switch
    {
        "System.Boolean" => "false",
        "System.Single" or "System.Double" => "0.0",
        "System.String" => string.Empty,
        "System.IntPtr" or "System.UIntPtr" => "0x0",
        _ when IsValueType(typeName) => "0",
        _ => string.Empty,
    };

    /// <summary>
    /// Pick the NumericUpDown range + editor kind for <paramref name="typeName"/>.
    /// Returns <see cref="MethodCallEditorKind.Text"/> + zero bounds for any
    /// type not in the sized-int set — floats keep the existing TextBox so the
    /// decimal-based NumericUpDown can't silently truncate <c>System.Double</c>
    /// inputs that fall outside the decimal range.
    /// </summary>
    private static (decimal Min, decimal Max, MethodCallEditorKind Kind)
        NumericRangeFor(string typeName) => typeName switch
    {
        "System.SByte"   => ((decimal)sbyte.MinValue, (decimal)sbyte.MaxValue,  MethodCallEditorKind.NumericInt),
        "System.Int16"   => ((decimal)short.MinValue, (decimal)short.MaxValue,  MethodCallEditorKind.NumericInt),
        "System.Int32"   => ((decimal)int.MinValue,   (decimal)int.MaxValue,    MethodCallEditorKind.NumericInt),
        "System.Int64"   => ((decimal)long.MinValue,  (decimal)long.MaxValue,   MethodCallEditorKind.NumericInt),
        "System.Byte"    => (0m, (decimal)byte.MaxValue,   MethodCallEditorKind.NumericUInt),
        "System.UInt16"  => (0m, (decimal)ushort.MaxValue, MethodCallEditorKind.NumericUInt),
        "System.UInt32"  => (0m, (decimal)uint.MaxValue,   MethodCallEditorKind.NumericUInt),
        "System.UInt64"  => (0m, (decimal)ulong.MaxValue,  MethodCallEditorKind.NumericUInt),
        "System.Boolean" => (0m, 0m,                       MethodCallEditorKind.Bool),
        _                => (0m, 0m,                       MethodCallEditorKind.Text),
    };
}
