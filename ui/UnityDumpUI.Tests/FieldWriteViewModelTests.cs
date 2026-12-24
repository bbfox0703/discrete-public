// FieldWriteViewModelTests — a value the field cannot hold is refused before anything is sent.

using System;
using System.IO;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class FieldWriteViewModelTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "FieldWriteViewModelTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public FieldWriteViewModelTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    // Nothing answers this pipe: a write that is sent ends in another error.
    private FieldWriteViewModel Editor(string type, string shown) => new(
        new BackendAdapter(new PipeClient("tests-never-connect")), _logger, "gold", type, "Game.Hero", "0x1000", shown);

    [Theory]
    [InlineData("System.Int32")]
    [InlineData("System.UInt64")]
    public async Task EmptiedNumberBox_IsRefused_NotSentWithTheOldNumber(string type)
    {
        FieldWriteViewModel vm = Editor(type, "100");
        Assert.Equal(100m, vm.NumericValue);

        vm.NumericValue = null;
        await vm.WriteCommand.ExecuteAsync(null);

        Assert.Equal("enter a number", vm.ErrorMessage);
    }

    [Theory]
    [InlineData("System.Single", "1e39")]
    [InlineData("System.Double", "1e999")]
    [InlineData("System.Double", "NaN")]
    public async Task NumberTheFieldCannotHold_IsRefused(string type, string text)
    {
        FieldWriteViewModel vm = Editor(type, "1.5");
        vm.FloatText = text;
        await vm.WriteCommand.ExecuteAsync(null);

        Assert.Contains("finite", vm.ErrorMessage);
    }
}
