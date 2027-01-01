// BrowserFilterSelectionTests.cs — typing in a filter of the Browser changes what is listed,
// not what is open. The list boxes are real ones: a list box writes null into the selection
// when its list empties, which the view model alone never does.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class BrowserFilterSelectionTests
{
    // Avalonia has one UI thread per process, the first that touches it, and another test can
    // have been first. A load context of its own gives a scenario an Avalonia of its own.
    private sealed class OwnAvalonia() : AssemblyLoadContext(nameof(BrowserFilterSelectionTests))
    {
        protected override Assembly? Load(AssemblyName name) =>
            new[] { "Avalonia", "UnityDumpUI", "DiscreteUI" }.Any(own => name.Name!.StartsWith(own, StringComparison.Ordinal))
                ? LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, name.Name + ".dll"))
                : null;
    }

    [Theory]
    [InlineData(nameof(AFilterThatStillListsTheSelection_LeavesItAlone))]
    [InlineData(nameof(AFilterThatHidesTheSelection_LeavesItOpen_AndMarksItAgainLater))]
    [InlineData(nameof(AfterAFilter_AClickStillSelects_AndDeselecting_StillCloses))]
    [InlineData(nameof(AHandoffToAnotherClass_ClosesTheOpenOne))]
    [InlineData(nameof(AListLoadedAnew_DropsASelectionThatIsNotInIt))]
    public Task Selection(string scenario)
    {
        Type here = typeof(BrowserFilterSelectionTests);
        Type own  = new OwnAvalonia().LoadFromAssemblyName(here.Assembly.GetName()).GetType(here.FullName!)!;
        return (Task)own.GetMethod(scenario, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
    }

    private sealed record Browser(AssemblyBrowserViewModel Vm, ListBox Assemblies, ListBox Classes, CommandPipe Game)
    {
        public AssemblyItem Assembly(string name) => Vm.Assemblies.Single(a => a.Name == name);

        public int Asked(string cmd) => Game.Seen.Count(r => r.Cmd == cmd);

        /// <summary>Clicks Assembly-CSharp and its class Player, and waits for what they show.</summary>
        public async Task OpenPlayerAsync()
        {
            Assemblies.SelectedItem = Assembly("Assembly-CSharp");
            await UiThread.Until(() => Vm.Classes.Count == 3, "the class list");
            Classes.SelectedItem = Vm.Classes.Single(c => c.Name == "Player");
            await UiThread.Until(() => Vm.Fields.Count == 1, "the class");
        }

        public void AssertPlayerIsOpen(bool assemblyListed = true, bool classListed = true)
        {
            Assert.Equal("Assembly-CSharp", Vm.SelectedAssembly?.Name);
            Assert.Equal("Player", Vm.SelectedClass?.Name);
            Assert.Same(assemblyListed ? Vm.SelectedAssembly : null, Assemblies.SelectedItem);
            Assert.Same(classListed ? Vm.SelectedClass : null, Classes.SelectedItem);
            Assert.Equal(3, Vm.Classes.Count);
            Assert.Equal("hp", Assert.Single(Vm.FilteredFields).Name);
            Assert.Equal(1, Vm.CurrentChainCountForTest);
            Assert.True(Vm.ExportCsxCommand.CanExecute(null));
            // Nothing was closed and loaded again.
            Assert.Equal(1, Asked("getClasses"));
            Assert.Equal(1, Asked("getClassInfo"));
        }
    }

    private static string Answer(string cmd, JsonElement args) => cmd switch
    {
        "getAssemblies" => """
            {"count":3,"assemblies":[{"name":"Assembly-CSharp"},{"name":"Plugins"},{"name":"mscorlib"}]}
            """.Trim(),
        "getClasses" => """
            {"count":3,"classes":[{"namespace":"Game","name":"Enemy"},{"namespace":"Game","name":"Player"},{"namespace":"Game","name":"PlayerBase"}]}
            """.Trim(),
        "getClassInfo" => $$"""
            {"namespace":"Game","name":"{{args.GetProperty("name").GetString()}}","fields":[{"name":"hp","type":"System.Int32","offset":16,"flags":1,"static":false}],"methods":[]}
            """.Trim(),
        _ => "{}",
    };

    private static Task WithBrowser(Func<Browser, Task> body) => UiThread.Run(async () =>
    {
        await using CommandPipe game = await CommandPipe.StartAsync((cmd, args) => Task.FromResult(Answer(cmd, args)));
        string dir = Path.Combine(Path.GetTempPath(), "BrowserFilterSelectionTests_" + Guid.NewGuid().ToString("N"));
        using var logger = new FileLogger(dir);
        var vm = new AssemblyBrowserViewModel(game.Adapter, logger);
        await vm.RefreshAssembliesCommand.ExecuteAsync(null);
        try
        {
            await body(new Browser(vm,
                Bound(vm, nameof(vm.FilteredAssemblies), nameof(vm.SelectedAssembly)),
                Bound(vm, nameof(vm.FilteredClasses), nameof(vm.SelectedClass)), game)).ConfigureAwait(true);
        }
        finally
        {
            logger.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    });

    private static ListBox Bound(object vm, string items, string selected)
    {
        var list = new ListBox { DataContext = vm };
        list.Bind(ItemsControl.ItemsSourceProperty, new Binding(items));
        list.Bind(SelectingItemsControl.SelectedItemProperty, new Binding(selected) { Mode = BindingMode.TwoWay });
        return list;
    }

    private static Task AFilterThatStillListsTheSelection_LeavesItAlone() => WithBrowser(async b =>
    {
        await b.OpenPlayerAsync();
        b.AssertPlayerIsOpen();

        foreach (string typed in new[] { "A", "As", "Assem", "" })
        {
            b.Vm.AssemblyFilter = typed;
            b.AssertPlayerIsOpen();
        }
        b.Vm.ExcludeSystemAssemblies = true;
        Assert.Equal(2, b.Vm.FilteredAssemblies.Count);
        b.AssertPlayerIsOpen();
        b.Vm.ExcludeSystemAssemblies = false;

        foreach (string typed in new[] { "P", "play", "Player", "" })
        {
            b.Vm.ClassFilter = typed;
            b.AssertPlayerIsOpen();
        }
    });

    private static Task AFilterThatHidesTheSelection_LeavesItOpen_AndMarksItAgainLater() => WithBrowser(async b =>
    {
        await b.OpenPlayerAsync();

        b.Vm.ClassFilter = "Enemy";
        b.AssertPlayerIsOpen(classListed: false);
        b.Vm.ClassFilter = "Enem";
        b.AssertPlayerIsOpen(classListed: false);
        b.Vm.AssemblyFilter = "mscor";
        b.AssertPlayerIsOpen(assemblyListed: false, classListed: false);

        b.Vm.AssemblyFilter = "";
        b.Vm.ClassFilter    = "";
        b.AssertPlayerIsOpen();
    });

    private static Task AfterAFilter_AClickStillSelects_AndDeselecting_StillCloses() => WithBrowser(async b =>
    {
        await b.OpenPlayerAsync();
        b.Vm.ClassFilter = "Enemy";

        b.Classes.SelectedItem = Assert.Single(b.Vm.FilteredClasses);
        Assert.Equal("Enemy", b.Vm.SelectedClass?.Name);
        await UiThread.Until(() => b.Vm.ParentChain == "Game.Enemy", "the clicked class");

        b.Classes.SelectedItem = null;
        Assert.Null(b.Vm.SelectedClass);
        Assert.Empty(b.Vm.Fields);

        b.Vm.AssemblyFilter = "mscor";
        b.Assemblies.SelectedItem = Assert.Single(b.Vm.FilteredAssemblies);
        Assert.Equal("mscorlib", b.Vm.SelectedAssembly?.Name);
        await UiThread.Until(() => b.Asked("getClasses") == 2, "the clicked assembly");
    });

    private static Task AHandoffToAnotherClass_ClosesTheOpenOne() => WithBrowser(async b =>
    {
        await b.OpenPlayerAsync();
        b.Vm.CloseClassOtherThan("Game", "Player");
        b.AssertPlayerIsOpen();

        b.Vm.CloseClassOtherThan("Game", "Enemy");
        Assert.Null(b.Vm.SelectedClass);
        Assert.Empty(b.Vm.Fields);
        Assert.Equal("Assembly-CSharp", b.Vm.SelectedAssembly?.Name);
    });

    private static Task AListLoadedAnew_DropsASelectionThatIsNotInIt() => WithBrowser(async b =>
    {
        await b.OpenPlayerAsync();
        b.Vm.AssemblyFilter = "mscor";

        await b.Vm.RefreshAssembliesCommand.ExecuteAsync(null);

        Assert.Null(b.Vm.SelectedAssembly);
        Assert.Null(b.Vm.SelectedClass);
        Assert.Null(b.Assemblies.SelectedItem);
        Assert.Empty(b.Vm.Classes);
        Assert.Empty(b.Vm.Fields);
    });
}
