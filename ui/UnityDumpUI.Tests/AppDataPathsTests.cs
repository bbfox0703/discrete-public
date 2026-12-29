// AppDataPathsTests — where the app keeps its per-user files, and that a test run stays out of them.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class AppDataPathsTests
{
    // Computed when a test runs, not at discovery.
    private static (string Relative, string Path)[] DefaultPaths() =>
    [
        ("discrete",                       BookmarkStore.DefaultDir()),
        (@"discrete\settings.json",        UserSettingsStore.DefaultSettingsPath()),
        (@"discrete\settings.json",        new UserSettingsStore().SettingsPath),
        (@"discrete\teleport-hotkeys.txt", TeleportHotkeyStore.DefaultPath()),
        (@"discrete\window-state.txt",     WindowStateStore.DefaultPath()),
        (@"discrete\snapshots",            SnapshotViewModel.DefaultSnapshotDbDirectory()),
        (@"discrete\Logs",                 FileLogger.LogRootDirectory()),
        (@"Discrete_Dumper\Logs",          FileLogger.LegacyLogRootDirectory()),
    ];

    [Fact]
    public void EveryDefaultPath_IsInTheTestFolder()
    {
        Assert.NotEqual(AppDataPaths.WindowsLocalAppData, TestAppData.Root);
        Assert.All(DefaultPaths(), p =>
            Assert.StartsWith(TestAppData.Root + @"\", p.Path, StringComparison.OrdinalIgnoreCase));
    }

    // A user's settings, bookmarks and snapshots are found by these names.
    [Fact]
    public void DefaultPaths_AreTheOnesUsersHave()
    {
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     AppDataPaths.WindowsLocalAppData);
        Assert.All(DefaultPaths(), p =>
            Assert.Equal(p.Relative, Path.GetRelativePath(AppDataPaths.LocalAppData, p.Path)));
    }

    // A path that is looked up elsewhere is one the redirect does not reach.
    [Fact]
    public void NoOtherFile_AsksWindowsForTheFolder()
    {
        var asks = new Regex(@"SpecialFolder\.(Local)?ApplicationData" +
                             @"|GetEnvironmentVariable\(\s*""(LOCAL)?APPDATA|ExpandEnvironmentVariables");
        string ui = Path.Combine(TestRepo.Root(), "ui");
        var asking = new List<string>();
        foreach (string project in new[] { "UnityDumpUI", "UnityDumpUI.Core", "UnityDumpUI.Tests" })
        {
            string folder = Path.Combine(ui, project);
            List<string> sources = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
                .Where(f => Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
                .ToList();
            Assert.NotEmpty(sources);
            asking.AddRange(sources.Where(f => asks.IsMatch(File.ReadAllText(f))).Select(f => Path.GetFileName(f)));
        }
        Assert.Equal(new[] { "AppDataPaths.cs", "AppDataPathsTests.cs" }, asking.Order(StringComparer.Ordinal));
    }
}
