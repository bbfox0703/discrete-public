// CeXmlSender.cs — "Send to CE" for a CE XML table, and what became of it.
//
// The table goes to the AOBMaker app, which builds it in CE. When CE certainly got
// nothing, the table goes to the clipboard instead and the status says so. When CE
// may have got some of it, the clipboard is left alone: a paste would be a second
// copy.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Services;

namespace UnityDumpUI.ViewModels;

public sealed partial class CeXmlSender : ObservableObject
{
    private readonly IAobMakerAppClient _app;
    private readonly IAobMakerBridge    _bridge;

    public CeXmlSender(IAobMakerAppClient app, IAobMakerBridge bridge, CePushGuard guard)
    {
        _app    = app;
        _bridge = bridge;
        Guard   = guard;
    }

    public CePushGuard Guard { get; }

    /// <summary>What became of the last table; null when there is nothing to read.</summary>
    [ObservableProperty] private string? _status;

    [RelayCommand]
    private void DismissStatus() => Status = null;

    /// <summary>Send a table; <see cref="Status"/> then says what happened. Returns a
    /// word or two for a progress label.</summary>
    /// <param name="description">Names the batch in AOBMaker's log.</param>
    /// <param name="copy">The clipboard, for a table that could not be sent.</param>
    /// <exception cref="OperationCanceledException">Cancelled while nothing had been sent.</exception>
    public async Task<string> SendAsync(string xml, string description, Func<string, Task<bool>>? copy,
                                        CancellationToken ct)
    {
        Status = null;
        CeTableImportPlan? plan = null;
        CeTableImportResult result;
        static CeTableImportResult TooLarge(int chars) => CeTableImportResult.Nothing(CeTableImportFailure.TooLarge,
            $"{chars:N0} characters, and AOBMaker takes at most {CeTableImportPlan.MaxBytes:N0} bytes");
        if (xml.Length > CeTableImportPlan.MaxBytes + CeTableImportPlan.MaxEnumListChars(xml))
        {
            result = TooLarge(xml.Length);
        }
        else
        {
            try
            {
                CeListSupport lists = await ListSupportAsync(xml, ct).ConfigureAwait(true);
                while (true)
                {
                    plan = await Task.Run(() => CeTableImportPlan.Build(xml, lists), ct).ConfigureAwait(true);
                    string sent = plan.Xml;
                    // The app drives the CE plugin while it imports, and the plugin serves one client at a time.
                    result = sent.Length > CeTableImportPlan.MaxBytes
                        ? TooLarge(sent.Length)
                        : await _bridge.RunExclusiveAsync(
                            () => _app.ImportCheatTableXmlAsync(sent, description, ct), ct).ConfigureAwait(true);
                    if (result.Failure != CeTableImportFailure.TooLarge || !result.NothingCreated || plan.EnumListsSent == 0)
                        break;
                    lists = CeListSupport.LocksOnly;
                }
            }
            catch (XmlException ex)
            {
                result = CeTableImportResult.Nothing(CeTableImportFailure.Failed, $"the table is not valid XML ({ex.Message})");
            }
        }

        if (result.Ok)
        {
            Status = plan!.DescribeImported(result);
            return "sent to CE";
        }
        if (!result.NothingCreated)
        {
            Status = "Send to CE: " + result.DescribeFailure();
            return "see the status line";
        }
        if (result.Failure == CeTableImportFailure.Cancelled)
        {
            Status = "Send to CE: cancelled, nothing was sent.";
            return "cancelled";
        }

        bool copied = copy is not null && await copy(xml).ConfigureAwait(true);
        Status = $"Nothing was sent to CE. {result.DescribeFailure()} "
               + (copied ? "The table is on the clipboard instead: paste it into CE's address list."
                         : ClipboardCopy.FailedText);
        return copied ? "copied, not sent" : "not sent";
    }

    /// <summary>Whether the app and the plugin keep the table's drop-down lists. An older one
    /// drops them, the locks of string records included, and need not say so.</summary>
    private async Task<CeListSupport> ListSupportAsync(string xml, CancellationToken ct)
    {
        if (!CeTableImportPlan.HasListsOrColors(xml)) return CeListSupport.Unknown;
        int? app = await _app.GetBuildNumberAsync(ct).ConfigureAwait(true);
        if (app < AobMakerResult.DropDownBuild) return CeListSupport.AppTooOld;
        var features = await _bridge.GetFeaturesAsync(ct).ConfigureAwait(true);
        if (features is not null && !features.Contains(AobMakerBridge.FeatureDropDown)) return CeListSupport.PluginTooOld;
        return app is null || features is null ? CeListSupport.Unknown : CeListSupport.Full;
    }
}
