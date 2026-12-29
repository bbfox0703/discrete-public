// AobMakerResult.cs — what a request to AOBMaker's CE plugin came back with, and
// the sentence the user reads for it.

using System;

namespace UnityDumpUI.Core.Services;

public enum AobMakerOutcome
{
    Ok,
    /// <summary>No AOBMaker plugin on the pipe.</summary>
    Unreachable,
    /// <summary>Windows refused the connection (different elevation or user).</summary>
    AccessDenied,
    /// <summary>The plugin is serving another client; nothing was sent.</summary>
    Busy,
    /// <summary>The plugin answered no; <see cref="AobMakerResult.Message"/> is its text.</summary>
    Refused,
    /// <summary>The plugin does not know the command.</summary>
    NotSupported,
    TimedOut,
    /// <summary>The connection ended without a usable reply.</summary>
    NoReply,
    Cancelled,
    /// <summary>The request was not sent; <see cref="AobMakerResult.Message"/> says why.</summary>
    NotSent,
}

/// <param name="Message">The plugin's text on a refusal or next to a success, or
/// the local reason.</param>
/// <param name="Activated">Whether CE enabled the new script. Null = not known;
/// never read it as true.</param>
/// <param name="MayHaveTakenEffect">No answer arrived, but the request did: CE may
/// have created the record, or still be about to.</param>
/// <param name="Folder">The CE folder the record went into, where that is certain.</param>
/// <param name="FolderUnsupported">The plugin is too old to put this kind of record into a folder.</param>
public sealed record AobMakerResult(
    AobMakerOutcome Outcome,
    string?         Message            = null,
    bool?           Activated          = null,
    bool            MayHaveTakenEffect = false,
    string?         Folder             = null,
    bool            FolderUnsupported  = false)
{
    public bool Ok => Outcome == AobMakerOutcome.Ok;

    /// <summary>The oldest AOBMaker release whose CE plugin reports <see cref="Activated"/>.</summary>
    public const string ActivationMinimumVersion = "v20260930";

    /// <summary>The oldest AOBMaker release whose CE plugin has the record-tree commands.</summary>
    public const string RecordTreeMinimumVersion = "v20260813";

    /// <summary>The oldest one that reports why a record tree failed.</summary>
    public const string RecordTreeReasonVersion = "v20260910";

    /// <summary>The oldest one that looks for the folder at the root only.</summary>
    public const string GroupAtRootVersion = "v20260930";

    /// <summary>The oldest AOBMaker release, plugin and app, with everything DiscreteUI relies on.</summary>
    public const string MinimumVersion = "v20260930";

    /// <summary>The oldest AOBMaker app that says what a CE XML import left out.</summary>
    public const string ImportDroppedVersion = "v20261125";

    /// <summary>The oldest release, plugin and app, that builds drop-down lists, colors and code
    /// pages, and puts a record tree into a folder.</summary>
    public const string DropDownVersion = "v20261227";

    /// <summary>The build number of <see cref="DropDownVersion"/>.</summary>
    public const int DropDownBuild = 201;

    private const string ActivationReasonPrefix = "CE did not activate the script:";

    /// <summary>Why the request did not succeed, and what to do about it.</summary>
    public string DescribeFailure()
    {
        string text = Outcome switch
        {
            AobMakerOutcome.Ok => string.Empty,
            AobMakerOutcome.Unreachable =>
                "AOBMaker pipe unavailable — open CE with the AOBMaker plugin loaded, then retry.",
            AobMakerOutcome.AccessDenied =>
                "Windows refused the connection to AOBMaker's CE plugin. Run DiscreteUI and CE at the same "
                + "elevation (both as administrator, or neither), under the same Windows user.",
            AobMakerOutcome.Busy =>
                "AOBMaker's CE plugin is busy with another request or client; nothing was sent. "
                + "Wait for CE to finish (look for an open CE dialog), then try again.",
            AobMakerOutcome.Refused =>
                $"AOBMaker's CE plugin refused: {Or(Message, "no reason given")}",
            AobMakerOutcome.NotSupported =>
                "This AOBMaker CE plugin does not know the command — update AOBMaker.",
            AobMakerOutcome.TimedOut => "No reply from CE in time.",
            AobMakerOutcome.NoReply =>
                string.IsNullOrEmpty(Message)
                    ? "AOBMaker's CE plugin closed the connection without a usable reply."
                    : $"The connection to AOBMaker's CE plugin failed: {Message}",
            AobMakerOutcome.Cancelled => "Cancelled.",
            _ => $"Nothing was sent: {Or(Message, "no reason given")}",
        };
        return MayHaveTakenEffect
            ? text + " It may exist in CE (CE may still be working) — check CE before retrying."
            : text;
    }

    /// <summary>The sentence for a create that succeeded.</summary>
    /// <param name="what">The record's name.</param>
    /// <param name="autoActivate">Whether the request asked CE to enable it.</param>
    public string DescribeCreated(string what, bool autoActivate)
    {
        string where = Folder is null ? " in CE" : $" in CE (folder '{Folder}')";
        if (!autoActivate) return $"Created '{what}'{where}, not enabled — tick it in CE to run it.";
        return Activated switch
        {
            true  => $"Created '{what}'{where}, and CE enabled it.",
            false => $"Created '{what}'{(Folder is null ? string.Empty : where)}, but CE did not enable it: {ActivationReason()}",
            null  => $"Created '{what}'{where}. This AOBMaker plugin does not report whether CE enabled it "
                   + $"({ActivationMinimumVersion} or later does) — check the tick in CE.",
        };
    }

    private string ActivationReason()
    {
        const string none = "CE gave no reason";
        string reason = Or(Message, none);
        return reason.StartsWith(ActivationReasonPrefix, StringComparison.Ordinal)
            ? Or(reason[ActivationReasonPrefix.Length..].Trim(), none)
            : reason;
    }

    private static string Or(string? text, string fallback) =>
        string.IsNullOrWhiteSpace(text) ? fallback : text;
}
