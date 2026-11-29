// CeXmlSender.cs — "Send to CE" for a CE XML table, and what became of it.
//
// The table goes to the AOBMaker app, which builds it in CE. When CE certainly got
// nothing, the table goes to the clipboard instead and the status says so. When CE
// may have got some of it, the clipboard is left alone: a paste would be a second
// copy.

using System;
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
                plan = await Task.Run(() => CeTableImportPlan.Build(xml), ct).ConfigureAwait(true);
                // The app drives the CE plugin while it imports, and the plugin serves one client at a time.
                result = plan.Xml.Length > CeTableImportPlan.MaxBytes
                    ? TooLarge(plan.Xml.Length)
                    : await _bridge.RunExclusiveAsync(
                        () => _app.ImportCheatTableXmlAsync(plan.Xml, description, ct), ct).ConfigureAwait(true);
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
}
