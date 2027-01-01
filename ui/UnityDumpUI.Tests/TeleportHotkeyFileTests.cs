// TeleportHotkeyFileTests.cs — hotkey rows with live registrations: a capture that presses a
// claimed combo, a combo that could not be claimed, and a binding file that cannot be read.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Input;
using UnityDumpUI.Core;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class TeleportHotkeyFileTests : IDisposable
{
    private const string OwnBindings = "save0=2,116\nrecall1=2,117\nback=2,120\n";   // Ctrl+F5 / F6 / F9

    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "TpHotkeyFile_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;
    private readonly BackendAdapter _backend =
        new(new PipeClient("Discrete_TpHotkeyFile_" + Guid.NewGuid().ToString("N")));

    public TeleportHotkeyFileTests()
    {
        Directory.CreateDirectory(_dir);
        _logger = new FileLogger(_dir);
    }

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>As Windows does it: a combo has one holder, whoever that is.</summary>
    private sealed class Hotkeys : IGlobalHotkeyService
    {
        public readonly Dictionary<string, Action> Live = new();
        public readonly HashSet<string> HeldByOthers = new();

        public IGlobalHotkeyRegistration? RegisterSpecific(uint modifiers, uint vk, string label, Action onPressed)
        {
            if (HeldByOthers.Contains(label) || !Live.TryAdd(label, onPressed)) return null;
            return new Reg(label, () => Live.Remove(label));
        }

        private sealed class Reg(string label, Action release) : IGlobalHotkeyRegistration
        {
            public string Label => label;
            public void Dispose() => release();
        }
    }

    private TeleportViewModel Vm(Hotkeys hotkeys) =>
        new(_backend, _logger) { HotkeyService = hotkeys, PostToUi = action => action() };

    private static TeleportHotkeyRow Row(TeleportViewModel vm, string id) => vm.HotkeyRows.Single(r => r.ActionId == id);

    // An action that runs says so in the status: nothing is connected here.
    private static void AssertNoActionRan(TeleportViewModel vm) => Assert.Null(vm.StatusMessage);

    // ── a claimed combo pressed during a capture ─────────────────────────────

    [Fact]
    public void Capturing_AComboOfAnotherRow_IsRefused_AndDoesNotRun()
    {
        var hotkeys = new Hotkeys();
        TeleportViewModel vm = Vm(hotkeys);
        vm.GlobalHotkeysEnabled = true;
        TeleportHotkeyRow save2 = Row(vm, "save1");
        save2.BeginCaptureCommand.Execute(null);

        hotkeys.Live["Ctrl+Num1"]();

        AssertNoActionRan(vm);
        Assert.False(vm.IsCapturingHotkey);
        Assert.False(save2.IsCapturing);
        Assert.Contains("'Ctrl+Num1' is already in use", vm.HotkeyStatus);
        Assert.Equal("Ctrl+Num2", save2.DisplayLabel);

        hotkeys.Live["Ctrl+Num1"]();   // the capture is over
        Assert.Contains("Not connected", vm.StatusMessage);
    }

    [Fact]
    public void Capturing_TheRowsOwnCombo_IsANoOp_AndDoesNotRun()
    {
        var hotkeys = new Hotkeys();
        TeleportViewModel vm = Vm(hotkeys);
        vm.GlobalHotkeysEnabled = true;
        Row(vm, "save0").BeginCaptureCommand.Execute(null);

        hotkeys.Live["Ctrl+Num1"]();

        AssertNoActionRan(vm);
        Assert.False(vm.IsCapturingHotkey);
        Assert.Contains("already Ctrl+Num1", vm.HotkeyStatus);
        Assert.Equal(7, hotkeys.Live.Count);
    }

    [Fact]
    public void AfterACancelledCapture_TheHotkeysRunAgain()
    {
        var hotkeys = new Hotkeys();
        TeleportViewModel vm = Vm(hotkeys);
        vm.GlobalHotkeysEnabled = true;
        Row(vm, "save1").BeginCaptureCommand.Execute(null);
        vm.CancelActiveCapture();   // Esc, a click elsewhere, the window losing focus

        hotkeys.Live["Ctrl+Num1"]();

        Assert.Contains("Not connected", vm.StatusMessage);
        Assert.Equal("Rebind cancelled.", vm.HotkeyStatus);
    }

    [Fact]
    public void APressMeantForACapture_DoesNotRun_WhenTheCaptureEndsFirst()
    {
        var hotkeys = new Hotkeys();
        var posted = new Queue<Action>();
        TeleportViewModel vm = Vm(hotkeys);
        vm.PostToUi = posted.Enqueue;
        vm.GlobalHotkeysEnabled = true;
        Row(vm, "save1").BeginCaptureCommand.Execute(null);
        hotkeys.Live["Ctrl+Num1"]();
        vm.CancelActiveCapture();

        posted.Dequeue()();

        AssertNoActionRan(vm);
        Assert.Equal("Rebind cancelled.", vm.HotkeyStatus);
    }

    // ── a combo that could not be claimed ────────────────────────────────────

    [Fact]
    public void AComboThatWasTaken_IsTriedAgain()
    {
        var hotkeys = new Hotkeys();
        hotkeys.HeldByOthers.Add("Ctrl+Num1");
        TeleportViewModel vm = Vm(hotkeys);
        vm.GlobalHotkeysEnabled = true;
        TeleportHotkeyRow row = Row(vm, "save0");
        Assert.True(row.Conflicted);

        row.BeginCaptureCommand.Execute(null);
        vm.ApplyCapturedKey(Key.NumPad1, KeyModifiers.Control);
        Assert.Contains("already in use", vm.HotkeyStatus);   // still taken
        Assert.True(row.Conflicted);                          // and still not live

        hotkeys.HeldByOthers.Clear();
        row.BeginCaptureCommand.Execute(null);
        vm.ApplyCapturedKey(Key.NumPad1, KeyModifiers.Control);
        Assert.Contains("Ctrl+Num1", hotkeys.Live.Keys);
        Assert.False(row.Conflicted);
        Assert.Contains("Bound Save marker 1", vm.HotkeyStatus);
    }

    // ── a binding file that cannot be read ───────────────────────────────────

    private string WriteFile(string text)
    {
        string path = Path.Combine(_dir, "hk.txt");
        File.WriteAllText(path, text);
        return path;
    }

    private static FileStream Hold(string path) => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);

    private TeleportViewModel LoadWhileHeld(string path, Hotkeys hotkeys)
    {
        TeleportViewModel vm = Vm(hotkeys);
        vm.HotkeyStore = new TeleportHotkeyStore(path);
        using (Hold(path)) vm.LoadHotkeys();
        Assert.Contains("can't be read", vm.HotkeyStatus);
        Assert.Equal("Ctrl+Num1", Row(vm, "save0").Label);   // the defaults stand in
        return vm;
    }

    private static Dictionary<string, TeleportHotkeyBinding> Saved(string path) => new TeleportHotkeyStore(path).Load()!;

    [Fact]
    public void AfterAFailedRead_ABind_KeepsTheSavedBindings()
    {
        string path = WriteFile(OwnBindings);
        TeleportViewModel vm = LoadWhileHeld(path, new Hotkeys());

        Row(vm, "forward").BeginCaptureCommand.Execute(null);
        vm.ApplyCapturedKey(Key.F7, KeyModifiers.Control);

        Dictionary<string, TeleportHotkeyBinding> saved = Saved(path);
        Assert.Equal(new[] { "back", "forward", "recall1", "save0" }, saved.Keys.Order());
        Assert.Equal("Ctrl+F5", saved["save0"].Label);
        Assert.Equal("Ctrl+F7", saved["forward"].Label);
        Assert.Equal("Ctrl+F5", Row(vm, "save0").Label);
        Assert.False(Row(vm, "undo").HasBinding);   // the user had cleared it
        Assert.DoesNotContain("can't be read", vm.HotkeyStatus);
    }

    [Fact]
    public void WhileTheFileStaysUnreadable_NothingIsWritten_AndTheChangesWinLater()
    {
        string path = WriteFile(OwnBindings);
        TeleportViewModel vm = LoadWhileHeld(path, new Hotkeys());

        using (Hold(path))
        {
            Row(vm, "forward").BeginCaptureCommand.Execute(null);
            vm.ApplyCapturedKey(Key.F7, KeyModifiers.Control);
            Assert.Contains("can't be read", vm.HotkeyStatus);
            Row(vm, "back").ClearCommand.Execute(null);
            Assert.Contains("can't be read", vm.HotkeyStatus);
            Row(vm, "save0").BeginCaptureCommand.Execute(null);
            vm.ApplyCapturedKey(Key.NumPad1, KeyModifiers.Control);   // what the row shows
        }
        Assert.Equal(OwnBindings, File.ReadAllText(path));

        Row(vm, "undo").ClearCommand.Execute(null);

        Dictionary<string, TeleportHotkeyBinding> saved = Saved(path);
        Assert.Equal(new[] { "forward", "recall1", "save0" }, saved.Keys.Order());
        Assert.Equal("Ctrl+Num1", saved["save0"].Label);
        Assert.Equal("Ctrl+F6", saved["recall1"].Label);
    }

    [Fact]
    public void AfterAFailedRead_EnablingRegistersTheSavedCombos()
    {
        string path = WriteFile(OwnBindings);
        var hotkeys = new Hotkeys();
        TeleportViewModel vm = LoadWhileHeld(path, hotkeys);

        vm.GlobalHotkeysEnabled = true;

        Assert.Equal(new[] { "Ctrl+F5", "Ctrl+F6", "Ctrl+F9" }, hotkeys.Live.Keys.Order());
        Assert.Equal(OwnBindings, File.ReadAllText(path));
    }

    [Fact]
    public void AfterAFailedRead_EnablingSavesWhatChangedMeanwhile()
    {
        string path = WriteFile(OwnBindings);
        TeleportViewModel vm = LoadWhileHeld(path, new Hotkeys());
        using (Hold(path))
        {
            Row(vm, "forward").BeginCaptureCommand.Execute(null);
            vm.ApplyCapturedKey(Key.F7, KeyModifiers.Control);
        }

        vm.GlobalHotkeysEnabled = true;

        Dictionary<string, TeleportHotkeyBinding> saved = Saved(path);
        Assert.Equal("Ctrl+F7", saved["forward"].Label);
        Assert.Equal("Ctrl+F5", saved["save0"].Label);
    }

    [Fact]
    public void AfterAFailedRead_AComboOfASavedBinding_IsTaken()
    {
        string path = WriteFile(OwnBindings);
        var hotkeys = new Hotkeys();
        TeleportViewModel vm = LoadWhileHeld(path, hotkeys);
        using (Hold(path)) vm.GlobalHotkeysEnabled = true;
        Assert.Contains("can't be read", vm.HotkeyStatus);

        Row(vm, "forward").BeginCaptureCommand.Execute(null);
        vm.ApplyCapturedKey(Key.F9, KeyModifiers.Control);   // saved for "back"

        Assert.Contains("already in use", vm.HotkeyStatus);
        Assert.Equal("Ctrl+F9", Row(vm, "back").DisplayLabel);
        Assert.Equal(3, hotkeys.Live.Count);
    }

    [Fact]
    public void AfterAFailedRead_AnEmptiedFile_IsStillRespected()
    {
        string path = WriteFile("# nothing bound\n");
        TeleportViewModel vm = LoadWhileHeld(path, new Hotkeys());

        Row(vm, "forward").BeginCaptureCommand.Execute(null);
        vm.ApplyCapturedKey(Key.F7, KeyModifiers.Control);

        Assert.Equal("forward", Assert.Single(Saved(path)).Key);
        Assert.Single(vm.HotkeyRows, r => r.HasBinding);
    }

    [Fact]
    public void Load_TellsAnUnreadableFileFromAnEmptyOne()
    {
        string path = WriteFile(string.Empty);
        var store = new TeleportHotkeyStore(path);
        Assert.Empty(store.Load()!);
        using (Hold(path)) Assert.Null(store.Load());
    }

    [Fact]
    public void Save_KeepsThePreviousFile_AndLeavesNoTempFile()
    {
        string path = WriteFile(OwnBindings);
        new TeleportHotkeyStore(path).Save(new Dictionary<string, TeleportHotkeyBinding> { ["undo"] = new(2, 0x70) });

        Assert.Equal("undo", Assert.Single(Saved(path)).Key);
        Assert.Equal(OwnBindings, File.ReadAllText(path + ".bak"));
        Assert.False(File.Exists(path + ".tmp"));
    }
}
