// PipeTargets.cs — the pipe names Discrete DLLs serve.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace UnityDumpUI.Core.Services;

/// <summary>Something to connect to: a game's own pipe, or the legacy pipe, which does not
/// say whose it is.</summary>
public sealed record PipeTarget(int? Pid, string ExeName, string? WindowTitle)
{
    public static PipeTarget ForProcess(int pid, string exeName, string? windowTitle = null)
        => new(pid, exeName, windowTitle);

    public static PipeTarget Legacy { get; } = new(null, "(legacy pipe)", null);

    public bool IsLegacy => Pid is null;

    public string PipeName => Pid is { } pid ? PipeTargets.NameFor(pid) : Constants.LegacyPipeName;
}

/// <summary>The Discrete pipes in a listing: the games' process ids, ascending, and whether
/// the legacy name is there.</summary>
public sealed record PipeScan(IReadOnlyList<int> Pids, bool LegacyPresent)
{
    public bool IsEmpty => Pids.Count == 0 && !LegacyPresent;
}

public static class PipeTargets
{
    /// <summary>The pipe a game serves, without the <c>\\.\pipe\</c> in front.</summary>
    public static string NameFor(int pid)
        => Constants.PipeNamePrefix + pid.ToString(CultureInfo.InvariantCulture);

    /// <summary>The process id in a game's pipe name. False for any other name: the prefix,
    /// then nothing but ASCII digits. Windows compares pipe names without case.</summary>
    public static bool TryParsePid(string? pipeName, out int pid)
    {
        pid = 0;
        if (pipeName is null
            || !pipeName.StartsWith(Constants.PipeNamePrefix, StringComparison.OrdinalIgnoreCase)) return false;
        ReadOnlySpan<char> digits = pipeName.AsSpan(Constants.PipeNamePrefix.Length);
        return digits.Length > 0 && digits.IndexOfAnyExceptInRange('0', '9') < 0
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0;
    }

    public static PipeScan Scan(IEnumerable<string> pipeNames)
    {
        var pids = new SortedSet<int>();
        bool legacy = false;
        foreach (string name in pipeNames)
        {
            if (TryParsePid(name, out int pid)) pids.Add(pid);
            else if (string.Equals(name, Constants.LegacyPipeName, StringComparison.OrdinalIgnoreCase)) legacy = true;
        }
        return new PipeScan(pids.ToList(), legacy);
    }
}
