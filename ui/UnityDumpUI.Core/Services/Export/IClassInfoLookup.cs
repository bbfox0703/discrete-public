// IClassInfoLookup.cs — async lookup that exporters use for recursive
// type drilldown.
//
// Exporters cannot reach into BackendAdapter directly (it lives in the same
// project but exporters should stay testable + injectable). Implementations
// should swallow soft errors (return null) so exporter recursion can fall
// through to "opaque pointer" gracefully, but let a cancellation and
// PipeDisconnectedException propagate: those end the export.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services.Export;

public interface IClassInfoLookup
{
    Task<GetClassInfoResult?> GetClassInfoAsync(
        string assembly, string @namespace, string name,
        CancellationToken ct = default);
}

/// <summary>
/// Adds live-process introspection on top of <see cref="IClassInfoLookup"/>.
/// CE XML's live-data export mode uses these to fetch concrete addresses
/// per array slot and per pointer field, so the generated CE table opens
/// at fully-resolved addresses instead of templated `+offset` chains the
/// user has to anchor manually.
/// </summary>
public interface ILiveExportSource : IClassInfoLookup
{
    Task<ReadMemoryResult> ReadMemoryAsync(
        string address, int size, CancellationToken ct = default);

    Task<WalkArrayResult> WalkArrayAsync(
        string address,
        string? elementType,
        int?    limit,
        int?    elementSize,
        string? elementAssembly,
        string? elementNamespace,
        string? elementName,
        CancellationToken ct = default);

    /// <summary>
    /// <c>walkInstance</c> — runtime field decode for the class spec at
    /// <paramref name="address"/>. The decoded fields carry enum / string /
    /// nested-class classification the static <see cref="IClassInfoLookup"/>
    /// path lacks, so the CE XML live export uses this (mirroring the
    /// Inspector) to emit enums as int leaves, strings as CE String entries,
    /// and to drill nested value-type structs.
    /// </summary>
    Task<WalkInstanceResult> WalkInstanceAsync(
        string address, string assembly, string? @namespace, string name,
        CancellationToken ct = default);

    /// <summary>
    /// <c>walkInstance</c> header-resolved variant — reads the runtime class
    /// pointer from the object header at <paramref name="address"/> and walks
    /// against that exact class. Resolves nested + generic instantiations
    /// (e.g. <c>List&lt;T&gt;</c> element classes) that name lookup can't find.
    /// </summary>
    Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(
        string address, CancellationToken ct = default);
}

/// <summary>One object to walk: by its header when <see cref="Name"/> is null, else as the
/// named class.</summary>
public readonly record struct WalkRequest(string Address, string? Assembly, string? Namespace, string? Name)
{
    public static WalkRequest FromHeader(string address) => new(address, null, null, null);
}

/// <summary>
/// Optional: several walks in one round trip. The answer to the request of the same index,
/// its own error included; it may be shorter than the request, and the rest was not walked.
/// </summary>
public interface IBatchWalkSource
{
    bool CanWalkInstances { get; }

    Task<IReadOnlyList<WalkInstanceResult>> WalkInstancesAsync(
        IReadOnlyList<WalkRequest> items, CancellationToken ct = default);
}

/// <summary>Optional: the named members of an enum.</summary>
public interface IEnumValuesSource
{
    Task<GetEnumValuesResult> GetEnumValuesAsync(
        string assembly, string @namespace, string className, CancellationToken ct = default);
}
