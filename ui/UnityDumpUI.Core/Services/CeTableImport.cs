// CeTableImport.cs — a CE <CheatTable> on its way through AOBMaker's
// ImportCheatTableXml: what is sent, what came back, and what the user reads.
//
// The import is not a paste. It leaves out what the plugin cannot set through CE's
// Lua, it is not rolled back when it fails part-way, and it always builds at the
// root of the address list. Contract: AOBMaker's API-AOBMaker-UI reference.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace UnityDumpUI.Core.Services;

public enum CeTableImportFailure
{
    /// <summary>The app imported the table.</summary>
    None,
    NotRunning,
    Busy,
    /// <summary>The app's caller check, or Windows, refused this process.</summary>
    Rejected,
    /// <summary>Over the message limit.</summary>
    TooLarge,
    /// <summary>The app is from before <see cref="AobMakerResult.MinimumVersion"/>.</summary>
    TooOld,
    /// <summary>The app answered no; <see cref="CeTableImportResult.Message"/> is its text.</summary>
    Failed,
    TimedOut,
    NoReply,
    Cancelled,
}

/// <summary>A CE element the import does not carry, and the records that had one.</summary>
public sealed record CeTableDropped(string Element, int Records, string? FirstDescription);

public sealed record CeTableImportResult
{
    private const string RefusedPrefix       = "Refused, nothing was created:";
    private const string BeginFailedPrefix   = "Begin failed:";
    private const string InternalErrorPrefix = "Internal error:";

    public CeTableImportFailure Failure { get; init; }
    public bool Ok => Failure == CeTableImportFailure.None;

    /// <summary>Records CE confirmed. Null = the reply does not say; 0 after a failure
    /// is "none confirmed", and only <see cref="NothingCreated"/> means none.</summary>
    public int? Created { get; init; }

    public string? Message { get; init; }

    /// <summary>What the reply says was left out. Null when it lists nothing, which an
    /// app before <see cref="AobMakerResult.ImportDroppedVersion"/> never does.</summary>
    public IReadOnlyList<CeTableDropped>? Dropped { get; init; }

    /// <summary>The import failed and CE certainly has no record of it, so another way
    /// in cannot make a second copy.</summary>
    public bool NothingCreated { get; init; }

    public static CeTableImportResult Nothing(CeTableImportFailure failure, string? message = null) =>
        new() { Failure = failure, Message = message, NothingCreated = true };

    /// <summary>Whether a refusal names a point before the first record. A reply without
    /// a count is from before AOBMaker reached CE, unless its handler broke.</summary>
    public static bool SaysNothingCreated(int? totalCreated, string message) =>
        message.StartsWith(RefusedPrefix, StringComparison.Ordinal)
        || message.StartsWith(BeginFailedPrefix, StringComparison.Ordinal)
        || (totalCreated is null && !message.StartsWith(InternalErrorPrefix, StringComparison.Ordinal));

    /// <summary>Why the import did not succeed, and what to do about it.</summary>
    public string DescribeFailure()
    {
        string text = Failure switch
        {
            CeTableImportFailure.None       => string.Empty,
            CeTableImportFailure.NotRunning => "The AOBMaker app is not running.",
            CeTableImportFailure.Busy       => "The AOBMaker app is busy with another request.",
            CeTableImportFailure.Rejected   =>
                "The AOBMaker app refused this caller. Run DiscreteUI, AOBMaker and CE at the same elevation "
                + "(all as administrator, or none), under the same Windows user.",
            CeTableImportFailure.TooLarge   => $"The table is too large for AOBMaker ({Message}).",
            CeTableImportFailure.TooOld     =>
                $"This AOBMaker app is older than {AobMakerResult.MinimumVersion}: it would leave parts of the table "
                + "out without saying so.",
            CeTableImportFailure.Failed     => $"AOBMaker: {Message?.TrimEnd('.')}.",
            CeTableImportFailure.TimedOut   => "The AOBMaker app did not answer in time.",
            CeTableImportFailure.Cancelled  => "Cancelled.",
            _                               => "The AOBMaker app closed the connection without a usable reply.",
        };
        if (Ok || NothingCreated) return text;
        return text + (Created is > 0
            ? $" {Created:N0} record(s) are in CE already, and AOBMaker does not take them back: "
              + "delete them before you send or paste the table again."
            : " Records may be in CE, or still arrive there (AOBMaker does not take them back): "
              + "check CE before you send or paste the table again.");
    }
}

/// <summary>Whether an import keeps drop-down lists: the lock of a string record, and the
/// names of an enum's values.</summary>
public enum CeListSupport
{
    /// <summary>AOBMaker was not asked, or could not say.</summary>
    Unknown,
    AppTooOld,
    PluginTooOld,
    /// <summary>The app and the plugin both build them, and colors and code pages too.</summary>
    Full,
    /// <summary>As <see cref="Full"/>, for a table that is over the message limit with its
    /// enum lists.</summary>
    LocksOnly,
}

/// <summary>The table as it is sent, and what is known about it beforehand.</summary>
public sealed class CeTableImportPlan
{
    /// <summary>CE writes a typed text whole, whatever the record's length, and a
    /// managed string has no spare room behind it. Where the lock against that does not
    /// survive, the row itself says it.</summary>
    internal const string StringWriteWarning =
        "  [view only: CE writes a longer text past the end of the string]";

    /// <summary>What one request to the app may hold, the table as JSON included.</summary>
    public const int MaxBytes = AobMakerPipe.MaxMessageSize;

    /// <summary>What CE gives a new record anyway: losing these loses nothing.</summary>
    private static readonly Dictionary<string, string> s_ceDefaults = new(StringComparer.Ordinal)
    {
        ["ZeroTerminate"] = "1", ["CodePage"] = "0", ["ShowAsBinary"] = "0",
    };

    private static readonly HashSet<string> s_carried = new(StringComparer.Ordinal)
    {
        "ID", "LastState", "Description", "VariableType", "AssemblerScript", "Address", "Offsets", "GroupHeader",
        "ShowAsHex", "ShowAsSigned", "Length", "Unicode", "Options", "CheatEntries",
        "BitStart", "BitLength", "ByteLength", "CustomType",
    };

    private static readonly HashSet<string> s_carriedWithLists = new(StringComparer.Ordinal)
    {
        "DropDownList", "DropDownListLink", "Color", "CodePage",
    };

    public required string Xml { get; init; }
    public required int Records { get; init; }

    public required CeListSupport Lists { get; init; }

    /// <summary>What this AOBMaker does not carry, counted here for the builds that do not say.</summary>
    public required IReadOnlyList<CeTableDropped> NotCarried { get; init; }

    /// <summary>String records whose lock against typing a value does not survive.</summary>
    public required int UnlockedStrings { get; init; }

    /// <summary>String records sent with their lock.</summary>
    public required int LockedStrings { get; init; }

    /// <summary>Enum records whose drop-down list is not sent.</summary>
    public required int EnumLists { get; init; }

    /// <summary>Enum records sent with their drop-down list.</summary>
    public required int EnumListsSent { get; init; }

    /// <summary>How many records have an enum drop-down. With <paramref name="remove"/> the
    /// table loses them: the rows that hold the shared lists would be empty rows in an import
    /// without lists, and an older plugin may refuse a table for them.</summary>
    private static int EnumListRecords(XDocument doc, bool remove)
    {
        var links = doc.Descendants("DropDownListLink").ToList();
        var lists = doc.Descendants("DropDownList")
            .Where(l => l.Attribute("DisplayValueAsItem")?.Value == "1" && l.Attribute("ReadOnly") is null).ToList();
        // A row that only holds a list, and the folder that only holds such rows.
        var owners = lists.Select(l => l.Parent!).Where(e => e.Element("Address") is null
            && e.Element("GroupHeader")?.Value == "1" && e.Element("CheatEntries") is null).ToList();
        int records = links.Count + lists.Count - owners.Count;
        if (!remove) return records;
        foreach (XElement l in links.Concat(lists))
        {
            if (l.PreviousNode is XText gap && string.IsNullOrWhiteSpace(gap.Value)) gap.Remove();
            l.Remove();
        }
        foreach (XElement owner in owners)
        {
            XElement? children = owner.Parent, folder = children?.Parent;
            owner.Remove();
            if (children is not null && !children.Elements().Any() && folder?.Name.LocalName == "CheatEntry"
                && folder.Element("Address") is null)
                folder.Remove();
        }
        return records;
    }

    /// <summary>Whether the table holds anything that <see cref="CeListSupport"/> decides.</summary>
    public static bool HasListsOrColors(string xml)
        => xml.Contains("<DropDownList", StringComparison.Ordinal) || xml.Contains("<Color>", StringComparison.Ordinal);

    /// <summary>Characters the enum drop-downs of a table may take, which can be left out; a table
    /// larger than that plus <see cref="MaxBytes"/> is too large whatever they are.</summary>
    public static int MaxEnumListChars(string xml)
        => xml.Contains("<DropDownList", StringComparison.Ordinal) ? MaxBytes : 0;

    /// <exception cref="XmlException">Not a table.</exception>
    public static CeTableImportPlan Build(string xml, CeListSupport lists)
    {
        bool locks = lists is CeListSupport.Full or CeListSupport.LocksOnly, enums = lists == CeListSupport.Full;
        XDocument doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        int enumLists = EnumListRecords(doc, remove: !enums);
        int records = 0, lockable = 0;
        var lost = new Dictionary<string, (int Records, string First)>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (XElement entry in doc.Descendants("CheatEntry"))
        {
            ++records;
            XElement? description = entry.Element("Description");
            string label = (description?.Value ?? string.Empty).Trim().Trim('"');
            foreach (XElement child in entry.Elements())
            {
                string name = child.Name.LocalName;
                string value = child.Value.Trim();
                if (s_carried.Contains(name) || (locks && s_carriedWithLists.Contains(name))
                    || (s_ceDefaults.TryGetValue(name, out string? standard) && value == standard)
                    || (!child.HasElements && !child.HasAttributes && value.Length == 0))
                    continue;
                if (lost.TryGetValue(name, out var seen))
                {
                    lost[name] = (seen.Records + 1, seen.First);
                }
                else
                {
                    lost[name] = (1, label);
                    order.Add(name);
                }
            }

            if (entry.Element("VariableType")?.Value == "String"
                && entry.Element("DropDownList")?.Attribute("ReadOnly")?.Value == "1")
            {
                ++lockable;
                if (!locks && description is not null && !description.Value.Contains("[view only", StringComparison.Ordinal))
                    description.Value = description.Value.EndsWith('"')
                        ? description.Value[..^1] + StringWriteWarning + "\""
                        : description.Value + StringWriteWarning;
            }
        }

        return new CeTableImportPlan
        {
            Xml             = (locks || lockable == 0) && (enums || enumLists == 0)
                ? xml : doc.ToString(SaveOptions.DisableFormatting),
            Lists           = lists,
            EnumLists       = enums ? 0 : enumLists,
            EnumListsSent   = enums ? enumLists : 0,
            Records         = records,
            NotCarried      = order.Select(n => new CeTableDropped(n, lost[n].Records, lost[n].First)).ToList(),
            UnlockedStrings = locks ? 0 : lockable,
            LockedStrings   = locks ? lockable : 0,
        };
    }

    /// <summary>Everything the user should know about an import that succeeded.</summary>
    public string DescribeImported(CeTableImportResult result)
    {
        var sb = new StringBuilder();
        int created = result.Created ?? Records;
        sb.Append("Sent to CE: ").Append(created.ToString("N0"));
        if (created != Records) sb.Append(" of ").Append(Records.ToString("N0"));
        sb.Append(" record(s), unticked, at the root of CE's address list.");

        if (result.Dropped is { Count: > 0 } dropped)
            sb.Append(" AOBMaker left out: ").Append(List(dropped)).Append('.');
        else if (NotCarried.Count > 0 && Lists is not (CeListSupport.Full or CeListSupport.LocksOnly))
            sb.Append(" AOBMaker did not say what it left out (before ").Append(AobMakerResult.ImportDroppedVersion)
              .Append(" it never does). The table has: ").Append(List(NotCarried))
              .Append("; check those records in CE.");

        // What the reply says goes before what was expected.
        bool lostLists = result.Dropped?.Any(d => d.Element is "DropDownList" or "DropDownListLink") == true;
        int unlocked = UnlockedStrings + (lostLists ? LockedStrings : 0);
        int numbers  = EnumLists + (lostLists ? EnumListsSent : 0);
        if (unlocked > 0)
            sb.Append(' ').Append(unlocked.ToString("N0"))
              .Append(Lists == CeListSupport.Unknown && !lostLists ? " string record(s) may not be" : " string record(s) are not")
              .Append(" locked in CE: a longer text typed there overwrites what follows the "
                      + "string in the game. ")
              .Append(UnlockedStrings > 0 ? "Their descriptions say so; a" : "A").Append(" pasted copy keeps the lock.");
        if (numbers > 0)
            sb.Append(' ').Append(numbers.ToString("N0"))
              .Append(" enum record(s) show plain numbers; a pasted copy has the names.");
        bool lostColors = (result.Dropped ?? NotCarried).Any(d => d.Element is "Color" or "CodePage");
        if (unlocked > 0 || numbers > 0 || lostColors) sb.Append(WhyLeftOut(lostLists));
        if (result.Message?.Contains("warning(s)", StringComparison.Ordinal) == true)
            sb.Append(" AOBMaker noted warnings; its log has them.");
        return sb.ToString();
    }

    private string WhyLeftOut(bool lostLists) => Lists switch
    {
        CeListSupport.AppTooOld    => $" This AOBMaker app is older than {AobMakerResult.DropDownVersion} and carries no drop-down lists, colors or code pages.",
        CeListSupport.PluginTooOld => $" AOBMaker's CE plugin is older than {AobMakerResult.DropDownVersion} and builds no drop-down lists, colors or code pages.",
        CeListSupport.LocksOnly when !lostLists && EnumLists > 0 => " With its enum lists the table is over AOBMaker's size limit.",
        CeListSupport.Unknown      => $" Drop-down lists, colors and code pages need {AobMakerResult.DropDownVersion} or later, the AOBMaker app and its CE "
                                      + "plugin, and DiscreteUI could not tell which ones run.",
        _                          => string.Empty,
    };

    private static string List(IEnumerable<CeTableDropped> items) =>
        string.Join(", ", items.Select(i =>
            $"{i.Element} ({i.Records:N0} record(s)"
            + (string.IsNullOrEmpty(i.FirstDescription) ? ")" : $", first '{i.FirstDescription}')")));
}
