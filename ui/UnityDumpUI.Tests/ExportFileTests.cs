// ExportFileTests.cs — an exported file is complete or not there, and the file it replaces
// stays as it was until then.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class ExportFileTests : IDisposable
{
    private const string Old = "the good export of last week";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ExportFileTests_" + Guid.NewGuid().ToString("N"));
    private readonly string _dir;
    private readonly FileLogger _logger;

    public ExportFileTests()
    {
        _dir = Directory.CreateDirectory(Path.Combine(_root, "exports")).FullName;
        _logger = new FileLogger(Path.Combine(_root, "logs"));
    }

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string At(string name) => Path.Combine(_dir, name);

    private string OldFile(string name)
    {
        File.WriteAllText(At(name), Old);
        return At(name);
    }

    private void OnlyFile(string path, string content)
    {
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir));
        Assert.Equal(content, File.ReadAllText(path));
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW")]
    private static extern bool CreateHardLink(string newName, string existing, IntPtr security);

    // ── the export commands ──────────────────────────────────────────────────

    // A second name of the old file shows whether the export wrote into it: a write that stops
    // half way would have left nothing else.
    private async Task ReplacesTheWholeFile(string name, Func<string, Task> export)
    {
        string path = OldFile(name);
        string sameFile = Path.Combine(_root, name + ".second-name");
        Assert.True(CreateHardLink(sameFile, path, IntPtr.Zero), $"hard link: {Marshal.GetLastPInvokeErrorMessage()}");

        await export(path);

        Assert.Equal(Old, File.ReadAllText(sameFile));
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir));
        string text = File.ReadAllText(path);
        Assert.Contains("Hero", text);
        Assert.NotEqual(0xEF, File.ReadAllBytes(path)[0]);   // no byte order mark
    }

    [Theory]
    [InlineData("h")]
    [InlineData("csx")]
    [InlineData("CT")]
    public Task AClassExport_DoesNotWriteIntoTheOldFile(string ext) => ReplacesTheWholeFile("Hero." + ext, async path =>
    {
        await using var pipe = await TeleportFakePipe.StartAsync(Array.Empty<string>(), Ct);
        AssemblyBrowserViewModel vm = BrowserOnHero(pipe.Adapter, path);
        await CommandFor(vm, ext).ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
    });

    private AssemblyBrowserViewModel BrowserOnHero(BackendAdapter backend, string path)
    {
        var vm = new AssemblyBrowserViewModel(backend, _logger)
        {
            SelectedClass = new ClassItem("Game", "Hero", 0x02000001),
            SaveFileAsync = (_, _, _) => Task.FromResult<string?>(path),
        };
        vm.SetLoadedChainForTest(new List<GetClassInfoResult>
        {
            new()
            {
                Namespace = "Game", Name = "Hero",
                Fields = new List<FieldEntry> { new() { Name = "HeroHealth", Type = "System.Int32", Offset = 16 } },
            },
        });
        return vm;
    }

    private static IAsyncRelayCommand CommandFor(AssemblyBrowserViewModel vm, string ext) => ext switch
    {
        "h"   => vm.ExportSdkHeaderCommand,
        "csx" => vm.ExportCsxCommand,
        _     => vm.ExportCeXmlCommand,
    };

    [Fact]
    public async Task AClassExportOverAnOpenFile_SaysWhy_AndTheOldOneStays()
    {
        string path = OldFile("Hero.h");
        await using var pipe = await TeleportFakePipe.StartAsync(Array.Empty<string>(), Ct);
        AssemblyBrowserViewModel vm = BrowserOnHero(pipe.Adapter, path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            await vm.ExportSdkHeaderCommand.ExecuteAsync(null);

        Assert.Contains("open in another program", vm.ErrorMessage);
        OnlyFile(path, Old);
    }

    private const string Assemblies = """{ "count": 1, "assemblies": [ { "name": "Assembly-CSharp" } ] }""";

    [Theory]
    [InlineData("x64dbg")]
    [InlineData("Ghidra")]
    [InlineData("IDA")]
    public Task ASymbolExport_DoesNotWriteIntoTheOldFile(string format) => ReplacesTheWholeFile("symbols." + format, path =>
        ExportFromTheMainWindow(path, """
            { "moduleName": "GameAssembly.dll", "moduleBase": "0x180000000", "moduleSize": 65536, "count": 1, "rows": [
              { "kind": "method", "assembly": "Assembly-CSharp", "namespace": "Game", "class": "Hero", "name": "Jump",
                "token": 100663297, "address": "0x180001000" } ] }
            """, vm => format switch
            {
                "x64dbg" => vm.ExportSymbolsX64dbgCommand,
                "Ghidra" => vm.ExportSymbolsGhidraCommand,
                _        => vm.ExportSymbolsIdaCommand,
            }));

    [Fact]
    public Task TheIl2cppHeaderExport_DoesNotWriteIntoTheOldFile() => ReplacesTheWholeFile("il2cpp.h", path =>
        ExportFromTheMainWindow(path, """
            { "count": 1, "scanned": 1, "rows": [
              { "assembly": "Assembly-CSharp", "namespace": "Game", "name": "Hero", "fields": [], "methods": [] } ] }
            """, vm => vm.ExportIl2cppHeaderCommand));

    private async Task ExportFromTheMainWindow(string path, string dump, Func<MainWindowViewModel, IAsyncRelayCommand> command)
    {
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Assemblies, dump }, Ct);
        // Without the constructor, which probes pipes and starts a log.
        var vm = (MainWindowViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
        Set("_backend", pipe.Adapter);
        Set("_logger", _logger);
        Set($"<{nameof(MainWindowViewModel.BulkGate)}>k__BackingField", new BulkOperationGate());
        vm.SaveFileAsync = (_, _, _) => Task.FromResult<string?>(path);
        vm.IsConnected = true;
        vm.SupportsStableMethodSymbols = true;
        Assert.True(command(vm).CanExecute(null));

        await command(vm).ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);

        void Set(string field, object value) =>
            typeof(MainWindowViewModel).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);
    }

    // ── the writer ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("a\nb\r\nc\rd")]
    [InlineData("\u6d3b\u4fe0\u50b3 \ud83d\udc09 \ud800 end")]   // and half a surrogate pair
    public async Task TheBytes_AreThoseOfAPlainWrite(string text)
    {
        string plain = Path.Combine(_root, "plain");
        await File.WriteAllTextAsync(plain, text, Ct);

        await ExportFile.WriteAllTextAsync(At("new.txt"), text, Ct);
        await ExportFile.WriteAllTextAsync(OldFile("old.txt"), text, Ct);

        Assert.Equal(File.ReadAllBytes(plain), File.ReadAllBytes(At("new.txt")));
        Assert.Equal(File.ReadAllBytes(plain), File.ReadAllBytes(At("old.txt")));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public async Task AWriteThatIsCancelledHalfWay_LeavesTheOldFile_AndNoOther()
    {
        string path = OldFile("big.h");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        string text = new('x', 64 * 1024 * 1024);

        Task write = ExportFile.WriteAllTextAsync(path, text, cts.Token);
        while (!write.IsCompleted && !(File.Exists(ExportFile.TempFor(path)) && new FileInfo(ExportFile.TempFor(path)).Length > 0))
            await Task.Yield();
        cts.Cancel();

        // On a machine that wrote all of it before the cancel, the new file is there, whole.
        bool cancelled = await Record.ExceptionAsync(() => write) is OperationCanceledException;
        OnlyFile(path, cancelled ? Old : text);
    }

    [Fact]
    public async Task ACancelledWrite_ChangesNothing()
    {
        string path = OldFile("a.h");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ExportFile.WriteAllTextAsync(path, "new", new CancellationToken(canceled: true)));
        OnlyFile(path, Old);
    }

    [Fact]
    public async Task AReadOnlyTarget_IsNotReplaced()
    {
        string path = OldFile("a.h");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var ex = await Assert.ThrowsAsync<IOException>(() => ExportFile.WriteAllTextAsync(path, "new", Ct));
            Assert.Contains("read-only", ex.Message);
            OnlyFile(path, Old);
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public async Task AFolderThatTakesNoNewFile_IsSaid_AndTheOldFileStays()
    {
        string path = OldFile("a.h");
        Directory.CreateDirectory(ExportFile.TempFor(path));   // "access denied", as for a folder without the right
        var ex = await Assert.ThrowsAsync<IOException>(() => ExportFile.WriteAllTextAsync(path, "new", Ct));
        Assert.Contains("Choose another folder", ex.Message);
        OnlyFile(path, Old);
    }

    [Fact]
    public async Task WhatAKilledProgramLeft_IsTakenOver()
    {
        string path = OldFile("a.h");
        File.WriteAllText(ExportFile.TempFor(path), new string('y', 5000));
        await ExportFile.WriteAllTextAsync(path, "new", Ct);
        OnlyFile(path, "new");
    }

    [Fact]
    public async Task ALongNameInADeepFolder_IsWritten()
    {
        string deep = Path.Combine(_root, new string('d', 120), new string('e', 120));
        Directory.CreateDirectory(deep);
        string path = Path.Combine(deep, new string('n', 251) + ".txt");
        await ExportFile.WriteAllTextAsync(path, "one", Ct);
        await ExportFile.WriteAllTextAsync(path, "two", Ct);
        Assert.Equal(new[] { path }, Directory.GetFiles(deep));
        Assert.Equal("two", File.ReadAllText(path));
    }

    [Fact]
    public async Task ALink_StaysALink_AndItsTargetIsReplaced()
    {
        string real = Path.Combine(_root, "real.h");
        File.WriteAllText(real, Old);
        try { File.CreateSymbolicLink(At("link.h"), real); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Windows lets this user make no symbolic links.");
        }
        await ExportFile.WriteAllTextAsync(At("link.h"), "new", Ct);
        Assert.Equal(real, new FileInfo(At("link.h")).LinkTarget);
        Assert.Equal("new", File.ReadAllText(real));
    }
}
