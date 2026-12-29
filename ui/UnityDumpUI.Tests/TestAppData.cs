// TestAppData.cs — a folder of its own for what the app keeps per user, for the whole test run.

using System;
using System.IO;
using System.Runtime.CompilerServices;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.Tests;

internal static class TestAppData
{
    /// <summary>Stands in for %LOCALAPPDATA%. Every test shares it, so one that reads a
    /// default store uses a game key of its own.</summary>
    public static readonly string Root =
        Path.Combine(Path.GetTempPath(), "DiscreteTestAppData_" + Guid.NewGuid().ToString("N"));

    // Before any test or fixture: a view model may open its default store in a field initializer.
    [ModuleInitializer]
    internal static void Redirect()
    {
        AppDataPaths.Redirect(Root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best-effort */ }
        };
    }
}
