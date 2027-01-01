// PivotDeltaPickTests.cs — the A and B of Find by value in delta mode stay the snapshots that were
// picked. The combo boxes are real ones, bound as the dialog binds them: a combo box writes null
// into the pick when its list empties, which the view model alone never does.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class PivotDeltaPickTests
{
    // See BrowserFilterSelectionTests: Avalonia has one UI thread per process.
    private sealed class OwnAvalonia() : AssemblyLoadContext(nameof(PivotDeltaPickTests))
    {
        protected override Assembly? Load(AssemblyName name) =>
            new[] { "Avalonia", "UnityDumpUI", "DiscreteUI" }.Any(own => name.Name!.StartsWith(own, StringComparison.Ordinal))
                ? LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, name.Name + ".dll"))
                : null;
    }

    public static TheoryData<string, bool> Scenarios
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (string s in new[]
                     {
                         nameof(ThePicksStay_WhenAnotherSnapshotGoesOrComes), nameof(APickThatGoes_LeavesItsBoxEmpty_AndTheRunAsks),
                         nameof(NothingIsPicked_BeforeTheUserDoes),
                     })
            {
                data.Add(s, true);    // the dialog is open
                data.Add(s, false);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public Task Picks(string scenario, bool dialogOpen)
    {
        Type here = typeof(PivotDeltaPickTests);
        Type own  = new OwnAvalonia().LoadFromAssemblyName(here.Assembly.GetName()).GetType(here.FullName!)!;
        return (Task)own.GetMethod(scenario, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [dialogOpen])!;
    }

    [Fact]
    public void TheDialog_BindsThePickedSnapshots()
    {
        XDocument window = XDocument.Load(Path.Combine(TestRepo.Root(), "ui", "UnityDumpUI", "Views", "PivotFindByValueWindow.axaml"));
        XElement[] boxes = window.Descendants().Where(e => e.Name.LocalName == "ComboBox").ToArray();
        Assert.Equal(new[] { "{Binding ClassPivot.LocatorSnapA, Mode=TwoWay}", "{Binding ClassPivot.LocatorSnapB, Mode=TwoWay}" },
                     boxes.Select(b => (string?)b.Attribute("SelectedItem")));
        Assert.All(boxes, b =>
        {
            Assert.Equal("{Binding ClassPivot.SelectionRows}", (string?)b.Attribute("ItemsSource"));
            Assert.Equal("{Binding DisplayLabel}", (string?)b.Attribute("DisplayMemberBinding"));
            Assert.Null(b.Attribute("SelectedIndex"));
        });
    }

    private sealed class Tab(SnapshotViewModel snapshots, PivotViewModel pivot, ComboBox[] boxes)
    {
        public PivotViewModel Pivot => pivot;

        // A snapshot taken at the given hour, whose player has that many hit points.
        public SnapshotEnvelope Add(int hour)
        {
            var env = new SnapshotEnvelope
            {
                ServerId = "s" + hour, Label = "s" + hour, CapturedAt = DateTime.UtcNow, CapturedAtUtc = $"2026-05-29T{hour}:00:00Z",
                GameBuildId = "b1", GameSessionId = "s", TotalClasses = 1, TotalInstances = 1, ClassesLoaded = true, IsDirty = true,
                Classes = new List<SnapshotClassEntry>
                {
                    new()
                    {
                        Assembly = "asm", Namespace = "G", Name = "Player",
                        Instances = new List<SnapshotInstanceEntry>
                        {
                            new()
                            {
                                Address = "0x1000",
                                Fields = new List<SnapshotFieldEntry> { new() { Name = "_hp", Type = "System.Int32", ValueRaw = $"{hour}" } },
                            },
                        },
                    },
                },
            };
            snapshots.Snapshots.Add(env);
            return env;
        }

        public void Drop(SnapshotEnvelope env)
        {
            snapshots.SelectedSnapshotA = env;
            snapshots.DropSnapshotACommand.Execute(null);
            Assert.DoesNotContain(env, snapshots.Snapshots);
        }

        public void Pick(SnapshotEnvelope a, SnapshotEnvelope b)
        {
            PivotSnapshotRow rowA = pivot.SelectionRows.Single(r => r.Snapshot == a), rowB = pivot.SelectionRows.Single(r => r.Snapshot == b);
            if (boxes.Length == 0) { pivot.LocatorSnapA = rowA; pivot.LocatorSnapB = rowB; }
            else                   { boxes[0].SelectedItem = rowA; boxes[1].SelectedItem = rowB; }
        }

        public void AssertPicked(SnapshotEnvelope? a, SnapshotEnvelope? b)
        {
            Assert.Same(a, pivot.LocatorSnapA?.Snapshot);
            Assert.Same(b, pivot.LocatorSnapB?.Snapshot);
            if (boxes.Length == 0) return;
            Assert.Same(a, (boxes[0].SelectedItem as PivotSnapshotRow)?.Snapshot);
            Assert.Same(b, (boxes[1].SelectedItem as PivotSnapshotRow)?.Snapshot);
        }

        public Task FindAsync(int delta)
        {
            pivot.LocatorDeltaMode = true;
            pivot.LocatorDelta     = $"{delta}";
            return pivot.FindByValueCommand.ExecuteAsync(null);
        }
    }

    private static Task WithTab(bool dialogOpen, Func<Tab, Task> body) => UiThread.Run(async () =>
    {
        string dir = Path.Combine(Path.GetTempPath(), "PivotDeltaPickTests_" + Guid.NewGuid().ToString("N"));
        var logger = new FileLogger(Path.Combine(dir, "logs"));
        try
        {
            var snapshots = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), logger,
                new UserSettingsStore(Path.Combine(dir, "settings.json"), logger), new UserSettings { AutoSaveSnapshots = false });
            var pivot = new PivotViewModel(snapshots, logger);
            await body(new Tab(snapshots, pivot, dialogOpen
                ? [Bound(pivot, nameof(pivot.LocatorSnapA)), Bound(pivot, nameof(pivot.LocatorSnapB))] : [])).ConfigureAwait(true);
        }
        finally
        {
            logger.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    });

    private static ComboBox Bound(PivotViewModel vm, string selected)
    {
        var box = new ComboBox { DataContext = vm };
        box.Bind(ItemsControl.ItemsSourceProperty, new Binding(nameof(vm.SelectionRows)));
        box.Bind(SelectingItemsControl.SelectedItemProperty, new Binding(selected) { Mode = BindingMode.TwoWay });
        return box;
    }

    private static Task ThePicksStay_WhenAnotherSnapshotGoesOrComes(bool dialogOpen) => WithTab(dialogOpen, async t =>
    {
        SnapshotEnvelope first = t.Add(11), a = t.Add(12), b = t.Add(15);
        t.Add(19);
        t.Pick(a, b);
        string? label = t.Pivot.LocatorSnapA?.DisplayLabel;   // as the box shows it
        t.Pivot.LocatorSnapA!.PropertyChanged += (row, e) =>
            { if (e.PropertyName == nameof(PivotSnapshotRow.DisplayLabel)) label = ((PivotSnapshotRow)row!).DisplayLabel; };

        t.Drop(first);
        t.AssertPicked(a, b);
        Assert.StartsWith("[0]", label);
        await t.FindAsync(15 - 12);
        Assert.Empty(t.Pivot.ErrorMessage);
        Assert.Equal("_hp", Assert.Single(t.Pivot.LocatorHits).FieldName);

        t.Add(10);   // an older one, as a database that is opened brings them
        t.AssertPicked(a, b);
        t.Add(20);
        t.AssertPicked(a, b);
        await t.FindAsync(15 - 12);
        Assert.Single(t.Pivot.LocatorHits);
    });

    private static Task APickThatGoes_LeavesItsBoxEmpty_AndTheRunAsks(bool dialogOpen) => WithTab(dialogOpen, async t =>
    {
        SnapshotEnvelope a = t.Add(11), b = t.Add(12), other = t.Add(15);
        t.Pick(a, b);

        t.Drop(a);
        t.AssertPicked(null, b);
        await t.FindAsync(1);
        Assert.Contains("Pick snapshot A", t.Pivot.ErrorMessage);
        Assert.Empty(t.Pivot.LocatorHits);

        t.Pick(other, b);
        await t.FindAsync(12 - 15);
        Assert.Empty(t.Pivot.ErrorMessage);
        Assert.Single(t.Pivot.LocatorHits);
    });

    private static Task NothingIsPicked_BeforeTheUserDoes(bool dialogOpen) => WithTab(dialogOpen, async t =>
    {
        t.Add(11);
        t.Add(12);
        t.AssertPicked(null, null);
        await t.FindAsync(1);
        Assert.Contains("Pick snapshot A", t.Pivot.ErrorMessage);
    });
}
