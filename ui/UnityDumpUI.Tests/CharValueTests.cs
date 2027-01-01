// CharValueTests.cs — a System.Char typed by the user: the write dialog, the freeze box and a
// method-call argument read the same text as the same character.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class CharValueTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "CharValueTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public CharValueTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private static Task<CommandPipe> StartGame() => CommandPipe.StartAsync((cmd, _) => Task.FromResult(
        cmd == "listFieldValuesAcrossInstances"
            ? "{\"count\":1,\"limit\":256,\"rows\":[{\"instance\":\"0x1000\",\"fieldAddress\":\"0x1020\",\"value\":65}]}"
            : "{\"ok\":true}"));

    private static long Written(CommandPipe game) =>
        game.Seen.Last(r => r.Cmd == "setInstanceField").Args.GetProperty("value").GetInt64();

    private FieldWriteViewModel Editor(CommandPipe game, string shown) =>
        new(game.Adapter, _logger, "grade", "System.Char", "Game.Hero", "0x1020", shown);

    [Theory]
    [InlineData("65", "A")]
    [InlineData("54", "6")]
    [InlineData("0", "00")]
    [InlineData("9", "09")]
    [InlineData("10", "10")]
    [InlineData("32", "32")]
    [InlineData("20013", "中")]
    [InlineData("55357", "55357")]   // half of a surrogate pair
    [InlineData("65535", "65535")]
    public async Task WriteDialog_ShowsTheCharacter_AndWritesItBackUnchanged(string shown, string editor)
    {
        await using CommandPipe game = await StartGame();
        FieldWriteViewModel vm = Editor(game, shown);
        Assert.Equal(editor, vm.CharText);

        await vm.WriteCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(long.Parse(shown), Written(game));
    }

    [Fact]
    public void EveryCharacter_ReadsBackFromItsText()
    {
        for (int code = 0; code <= char.MaxValue; code++)
        {
            string text = SetFieldValueParser.FormatChar((char)code);
            Assert.True(SetFieldValueParser.TryParseChar(text, out char back) && back == code, $"{code}: '{text}'");
        }
    }

    [Theory]
    [InlineData("A", 65)]
    [InlineData("6", 54)]
    [InlineData(" ", 32)]
    [InlineData("65", 65)]
    [InlineData("009", 9)]
    [InlineData(" A ", 65)]
    [InlineData(" 65 ", 65)]
    public async Task EverySurface_ReadsTheSameText_AsTheSameCharacter(string typed, int code)
    {
        await using CommandPipe game = await StartGame();
        FieldWriteViewModel dialog = Editor(game, "66");
        dialog.CharText = typed;
        await dialog.WriteCommand.ExecuteAsync(null);
        Assert.Equal(code, Written(game));

        MethodCallViewModel call = Call(game.Adapter, typed);
        await call.CallCommand.ExecuteAsync(null);
        JsonElement arg = game.Seen.Last(r => r.Cmd == "callMethod").Args.GetProperty("args")[0];
        Assert.Equal(code, arg.GetProperty("value").GetInt32());

        var ce = new FakeAobMakerBridge();
        call.AobMaker = ce;
        await call.SendToCeTableCommand.ExecuteAsync(null);
        Assert.Contains($"argChar({code})", Assert.Single(ce.Scripts).Script);
    }

    [Theory]
    [InlineData("")]
    [InlineData("AB")]
    [InlineData("65536")]
    [InlineData("-65")]
    [InlineData("😀")]
    public async Task WhatIsNoCharacter_IsRefused_NotCutShort(string typed)
    {
        await using CommandPipe game = await StartGame();
        FieldWriteViewModel dialog = Editor(game, "66");
        dialog.CharText = typed;
        await dialog.WriteCommand.ExecuteAsync(null);
        Assert.Contains("char", dialog.ErrorMessage);

        MethodCallViewModel call = Call(game.Adapter, typed);
        await call.CallCommand.ExecuteAsync(null);
        Assert.Contains("character", call.ResultError);
        Assert.Empty(game.Seen);
    }

    [Fact]
    public Task Freeze_AtACode_HoldsThatCharacter_AndSaysWhich() => UiThread.Run(async () =>
    {
        await using CommandPipe game = await StartGame();
        var vm = new FieldAcrossInstancesViewModel(
            game.Adapter, _logger, "Assembly-CSharp", "Game", "Hero", "grade", "System.Char", 0x20)
        {
            FreezeValueInput = "65",
        };
        try
        {
            vm.IsFrozen = true;
            await UiThread.Until(() => vm.FreezeStatus.StartsWith("Frozen", StringComparison.Ordinal), "the first writes");
            Assert.Equal(65, Written(game));
            Assert.Equal("Frozen 1/1 instance(s) at 65 (character code 65).", vm.FreezeStatus);

            vm.FreezeValueInput = "6";
            await UiThread.Until(() => vm.FreezeStatus == "Frozen 1/1 instance(s) at 6 (character code 54).", "the digit");
        }
        finally { vm.Cleanup(); }
    });

    private MethodCallViewModel Call(BackendAdapter backend, string typed)
    {
        var vm = new MethodCallViewModel(
            backend, _logger, "Assembly-CSharp", "Game", "Hero", "SetGrade", "(System.Char)", "(System.Char)",
            new[] { "System.Char" }, new[] { "grade" }, "System.Void", isStatic: true);
        vm.Params[0].ValueText = typed;
        return vm;
    }
}
