// TestRepo.cs — the checkout this test run was built from, for tests that read source files.

using System;
using System.IO;

namespace UnityDumpUI.Tests;

internal static class TestRepo
{
    public static string Root()
    {
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "dll", "src", "shared", "ExportAPI.cpp"))) return d.FullName;
        throw new InvalidOperationException("repository root not found above " + AppContext.BaseDirectory);
    }
}
