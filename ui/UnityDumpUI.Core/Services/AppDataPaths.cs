// AppDataPaths.cs — the per-user folder everything the app keeps is under.

using System;
using System.IO;

namespace UnityDumpUI.Core.Services;

/// <summary>Where the app keeps its per-user files. A new per-user path starts here,
/// so that a test run never writes to the user's own files.</summary>
public static class AppDataPaths
{
    private static string? s_redirect;

    /// <summary><c>%LOCALAPPDATA%</c>, or the folder a test run put in its place.</summary>
    public static string LocalAppData => s_redirect ?? WindowsLocalAppData;

    /// <summary><c>%LOCALAPPDATA%\discrete</c>. Not created here.</summary>
    public static string AppFolder => Path.Combine(LocalAppData, Constants.AppDataFolderName);

    /// <summary>The folder Windows gives, whatever <see cref="Redirect"/> was told.</summary>
    internal static string WindowsLocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Tests: .NET asks Windows for the folder and ignores the LOCALAPPDATA
    /// variable, so a test process cannot be redirected from outside.</summary>
    internal static void Redirect(string localAppData) => s_redirect = localAppData;
}
