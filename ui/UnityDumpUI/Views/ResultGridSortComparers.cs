// ResultGridSortComparers.cs — typed sort comparers of the main window's scan-result
// grids, keyed by each column's SortMemberPath. See DataGridSortComparers.cs for why a
// column needs one.

using System.Collections;
using System.Collections.Generic;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;

namespace UnityDumpUI.Views;

internal static class ResultGridSortComparers
{
    internal static readonly IReadOnlyDictionary<string, IComparer> RelatedObjects =
        new Dictionary<string, IComparer>
        {
            ["KindLabel"]    = DataGridSortComparers.Ordinal<RelatedObject>(r => r.KindLabel),
            ["Label"]        = DataGridSortComparers.Ordinal<RelatedObject>(r => r.Label),
            ["ClassDisplay"] = DataGridSortComparers.Ordinal<RelatedObject>(r => r.ClassDisplay),
            ["Address"]      = DataGridSortComparers.Hex    <RelatedObject>(r => r.Address),
        };

    internal static readonly IReadOnlyDictionary<string, IComparer> StatFindings =
        new Dictionary<string, IComparer>
        {
            // By how much was confirmed: the marks themselves have no useful text order.
            ["ConfirmedMark"] = DataGridSortComparers.Number<StatFindingRow>(
                r => r.IsConfirmed ? 2 : r.ConfirmedMark.Length > 0 ? 1 : 0),
            ["Category"]      = DataGridSortComparers.Ordinal<StatFindingRow>(r => r.Category),
            ["ClassDisplay"]  = DataGridSortComparers.Ordinal<StatFindingRow>(r => r.ClassDisplay),
            ["Member"]        = DataGridSortComparers.Ordinal<StatFindingRow>(r => r.Member),
            ["Type"]          = DataGridSortComparers.Ordinal<StatFindingRow>(r => r.Type),
            ["OffsetLabel"]   = DataGridSortComparers.Hex    <StatFindingRow>(r => r.OffsetLabel),
            ["LiveValue"]     = DataGridSortComparers.NumericOrString<StatFindingRow>(r => r.LiveValue),
            ["Score"]         = DataGridSortComparers.Number <StatFindingRow>(r => r.Score),
            ["Confidence"]    = DataGridSortComparers.Number <StatFindingRow>(r => r.Confidence),
            ["Keywords"]      = DataGridSortComparers.Ordinal<StatFindingRow>(r => r.Keywords),
            ["StaticLabel"]   = DataGridSortComparers.Ordinal<StatFindingRow>(r => r.StaticLabel),
        };

    internal static readonly IReadOnlyDictionary<string, IComparer> MethodFindings =
        new Dictionary<string, IComparer>
        {
            ["Category"]     = DataGridSortComparers.Ordinal<MethodFindingRow>(r => r.Category),
            ["ClassDisplay"] = DataGridSortComparers.Ordinal<MethodFindingRow>(r => r.ClassDisplay),
            ["Method"]       = DataGridSortComparers.Ordinal<MethodFindingRow>(r => r.Method),
            ["Score"]        = DataGridSortComparers.Number <MethodFindingRow>(r => r.Score),
            ["Keywords"]     = DataGridSortComparers.Ordinal<MethodFindingRow>(r => r.Keywords),
            ["StaticLabel"]  = DataGridSortComparers.Ordinal<MethodFindingRow>(r => r.StaticLabel),
        };

    /// <summary>For every grid that lists group candidates, whatever scanned them.</summary>
    internal static readonly IReadOnlyDictionary<string, IComparer> GroupCandidates =
        new Dictionary<string, IComparer>
        {
            ["ClassDisplay"] = DataGridSortComparers.Ordinal<GroupCandidateRow>(r => r.ClassDisplay),
            ["InstanceAddr"] = DataGridSortComparers.Hex    <GroupCandidateRow>(r => r.InstanceAddr),
            // The text starts with the matched field, so this groups equal matches.
            ["Summary"]      = DataGridSortComparers.Ordinal<GroupCandidateRow>(r => r.Summary),
        };

    internal static readonly IReadOnlyDictionary<string, IComparer> SpcResults =
        new Dictionary<string, IComparer>
        {
            ["ClassFqn"]        = DataGridSortComparers.Ordinal<SpcMatch>(r => r.ClassFqn),
            ["FieldName"]       = DataGridSortComparers.Ordinal<SpcMatch>(r => r.FieldName),
            ["FieldType"]       = DataGridSortComparers.Ordinal<SpcMatch>(r => r.FieldType),
            ["InstanceAddress"] = DataGridSortComparers.Hex    <SpcMatch>(r => r.InstanceAddress),
            ["ValueDisplays"]   = DataGridSortComparers.NumericOrStringSequence<SpcMatch>(r => r.ValueDisplays),
        };
}
