// EngineAssemblies.cs — which assembly holds a UnityEngine class. Unity 2017.2 split the one
// UnityEngine.dll into modules, so a caller names the module first and the single DLL next.

using System;

namespace UnityDumpUI.Core.Services;

/// <summary>The assemblies to try for an engine class, and how to tell that one of them does
/// not have it.</summary>
internal static class EngineAssemblies
{
    /// <summary>For a class of the core module.</summary>
    public static readonly string[] Core = { "UnityEngine.CoreModule", "UnityEngine" };

    /// <summary>For a class of the physics module.</summary>
    public static readonly string[] Physics = { "UnityEngine.PhysicsModule", "UnityEngine" };

    /// <summary>True when the game answered that it has no such assembly, or no such class: the
    /// next candidate may have it. With any other error, asking elsewhere would only hide the
    /// reason.</summary>
    public static bool IsNotHere(string? error) =>
        IsNoAssembly(error)
        || (error is not null && error.Contains("class not found", StringComparison.OrdinalIgnoreCase));

    /// <summary>The answer to report when every candidate missed. A game without a module has no
    /// single DLL either, so that second miss says nothing: the first one names the module.</summary>
    public static CallMethodResult ClearerMiss(CallMethodResult? earlier, CallMethodResult later) =>
        earlier is not null && IsNoAssembly(later.Error) ? earlier : later;

    private static bool IsNoAssembly(string? error) =>
        error is not null && error.Contains("assembly not found", StringComparison.OrdinalIgnoreCase);
}
