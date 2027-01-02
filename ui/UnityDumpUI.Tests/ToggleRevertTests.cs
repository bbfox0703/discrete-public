// ToggleRevertTests — a toggle that a view model takes back shows it. The toggles are real ones:
// a bound control does not listen while it hands over its own value, which the view model alone
// never shows.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class ToggleRevertTests
{
    // See BrowserFilterSelectionTests: Avalonia has one UI thread per process.
    private sealed class OwnAvalonia() : AssemblyLoadContext(nameof(ToggleRevertTests))
    {
        protected override Assembly? Load(AssemblyName name) =>
            new[] { "Avalonia", "UnityDumpUI", "DiscreteUI" }.Any(own => name.Name!.StartsWith(own, StringComparison.Ordinal))
                ? LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, name.Name + ".dll"))
                : null;
    }

    [Theory]
    [InlineData(nameof(AFreezeThatIsRefused_ShowsOff_AtEveryClick))]
    [InlineData(nameof(AFreezeWhoseLoopEndsAtOnce_ShowsOff))]
    [InlineData(nameof(KeepForegroundWithoutAGame_ShowsOff_AtEveryClick))]
    public Task Toggle(string scenario)
    {
        Type here = typeof(ToggleRevertTests);
        Type own  = new OwnAvalonia().LoadFromAssemblyName(here.Assembly.GetName()).GetType(here.FullName!)!;
        return (Task)own.GetMethod(scenario, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
    }

    private static ToggleButton Bound(object vm, string property)
    {
        var toggle = new ToggleButton { DataContext = vm };
        toggle.Bind(ToggleButton.IsCheckedProperty, new Binding(property) { Mode = BindingMode.TwoWay });
        return toggle;
    }

    // What a click does to the value.
    private static void Click(ToggleButton toggle) =>
        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, toggle.IsChecked != true);

    private static Task WithoutGame(Func<BackendAdapter, FileLogger, Task> body) => UiThread.Run(async () =>
    {
        string dir = Path.Combine(Path.GetTempPath(), "ToggleRevertTests_" + Guid.NewGuid().ToString("N"));
        var logger = new FileLogger(dir);
        try { await body(new BackendAdapter(new PipeClient("tests-never-connect")), logger).ConfigureAwait(true); }
        finally
        {
            logger.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    });

    private static FieldAcrossInstancesViewModel Window(BackendAdapter backend, FileLogger logger) =>
        new(backend, logger, "Assembly-CSharp", "Game", "Enemy", "hp", "System.Int32", 0x20);

    private static Task AFreezeThatIsRefused_ShowsOff_AtEveryClick() => WithoutGame(async (backend, logger) =>
    {
        FieldAcrossInstancesViewModel vm = Window(backend, logger);
        ToggleButton toggle = Bound(vm, nameof(vm.IsFrozen));
        vm.FreezeValueInput = "abc";
        for (int click = 0; click < 3; click++)
        {
            vm.FreezeStatus = string.Empty;
            Click(toggle);
            await UiThread.Until(() => !vm.IsFrozen && toggle.IsChecked == false, $"click {click} shows off");
            Assert.Equal("'abc' is not a whole number", vm.FreezeStatus);
        }
    });

    private static Task AFreezeWhoseLoopEndsAtOnce_ShowsOff() => WithoutGame(async (backend, logger) =>
    {
        FieldAcrossInstancesViewModel vm = Window(backend, logger);
        ToggleButton toggle = Bound(vm, nameof(vm.IsFrozen));
        bool failed = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (failed || e.PropertyName != nameof(vm.FreezeStatus)) return;
            failed = true;
            throw new InvalidOperationException("the view is gone");
        };
        vm.FreezeValueInput = "5";
        Click(toggle);
        await UiThread.Until(() => !vm.IsFrozen && toggle.IsChecked == false, "the toggle shows off");
        Assert.Contains("the view is gone", vm.FreezeStatus);
    });

    private static Task KeepForegroundWithoutAGame_ShowsOff_AtEveryClick() => WithoutGame(async (backend, logger) =>
    {
        var vm = new TeleportViewModel(backend, logger);
        ToggleButton toggle = Bound(vm, nameof(vm.KeepForegroundEnabled));
        for (int click = 0; click < 3; click++)
        {
            vm.KeepForegroundStatus = string.Empty;
            Click(toggle);
            await UiThread.Until(() => !vm.KeepForegroundEnabled && toggle.IsChecked == false, $"click {click} shows off");
            Assert.Contains("Not connected", vm.KeepForegroundStatus);
        }
    });
}
