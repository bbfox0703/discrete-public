// FieldWriteViewModelTests — a value the field cannot hold is refused before anything is sent.

using System;
using System.IO;
using System.Threading.Tasks;
using System.Xml.Linq;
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
        Assert.Equal("100", vm.IntegerText);

        vm.IntegerText = string.Empty;
        await vm.WriteCommand.ExecuteAsync(null);

        Assert.Equal("enter a number", vm.ErrorMessage);
    }

    [Theory]
    [InlineData("System.Int32", "abc", "is not a whole number")]
    [InlineData("System.Int32", "0x0C", "is not a whole number")]
    [InlineData("System.Int32", "Poisoned", "is not a whole number")]
    [InlineData("System.Int32", "99999999999", "is outside the range of the field (-2147483648 to 2147483647)")]
    [InlineData("System.Byte", "-1", "is outside the range of the field (0 to 255)")]
    [InlineData("System.UInt64", "18446744073709551616", "is outside the range of the field (0 to 18446744073709551615)")]
    public Task TextThatIsNoValueOfAnIntegerField_IsRefused_AndTheWindowStays(string type, string text, string why) =>
        UiThread.Run(async () =>
        {
            await using CommandPipe game = await CommandPipe.StartAsync((_, _) => Task.FromResult("{\"ok\":true,\"written\":4}"));
            var vm = new FieldWriteViewModel(game.Adapter, _logger, "gold", type, "Game.Hero", "0x1000", "100");
            bool closed = false;
            vm.CloseRequested += (_, _) => closed = true;

            vm.IntegerText = text;
            await vm.WriteCommand.ExecuteAsync(null);
            Assert.Equal($"'{text}' {why}", vm.ErrorMessage);
            Assert.False(closed);
            Assert.Empty(game.Seen);

            vm.IntegerText = " 7 ";
            await vm.WriteCommand.ExecuteAsync(null);
            Assert.Null(vm.ErrorMessage);
            Assert.True(closed);
            Assert.Equal("7", Assert.Single(game.Seen).Args.GetProperty("value").GetRawText());
        });

    // A numeric box keeps its last number behind text it cannot read, so the view model would
    // never see what was typed.
    [Fact]
    public void TheIntegerEditor_HandsOverTheTextAsItIsTyped()
    {
        XDocument window = XDocument.Load(Path.Combine(TestRepo.Root(), "ui", "UnityDumpUI", "Views", "FieldWriteWindow.axaml"));
        XElement editor = Assert.Single(window.Descendants(), e => (string?)e.Attribute("IsVisible") == "{Binding IsEditorInteger}");
        Assert.Equal("TextBox", editor.Name.LocalName);
        Assert.Equal("{Binding IntegerText, Mode=TwoWay}", (string?)editor.Attribute("Text"));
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
