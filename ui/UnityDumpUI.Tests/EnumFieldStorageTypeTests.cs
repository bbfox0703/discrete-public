// EnumFieldStorageTypeTests.cs — an enum field is listed, frozen and written by its underlying
// type: the pipe decodes and writes by type name, and an enum's name does not tell the width.

using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using UnityDumpUI.Views;
using Xunit;

namespace UnityDumpUI.Tests;

public class EnumFieldStorageTypeTests
{
    private static WalkedFieldNode Node(string type, bool isEnum = false, string? underlying = null)
        => WalkedFieldNode.FromInstanceField(
            new WalkedField
            {
                Name = "state", Type = type, Offset = 0x20, Address = "0x1020",
                IsEnum = isEnum, UnderlyingType = underlying,
                Value = JsonDocument.Parse("2").RootElement,
            },
            indent: 0, new WalkedFieldActions());

    [Theory]
    [InlineData("Game.EnemyState", true,  "System.Int32", "System.Int32", "Game.EnemyState (enum, underlying System.Int32)")]
    [InlineData("Game.Rank",       true,  "System.Byte",  "System.Byte",  "Game.Rank (enum, underlying System.Byte)")]
    [InlineData("Game.EnemyState", true,  null,           "Game.EnemyState", "Game.EnemyState")]
    [InlineData("System.Single",   false, null,           "System.Single",   "System.Single")]
    public void StorageType_IsTheUnderlyingTypeOfAnEnum(
        string type, bool isEnum, string? underlying, string storage, string label)
    {
        WalkedFieldNode node = Node(type, isEnum, underlying);
        Assert.Equal(storage, MainWindow.StorageTypeOf(node));
        Assert.Equal(label,   MainWindow.FieldTypeLabelOf(node));
    }

    [Theory]
    [InlineData("System.Int32", "int32")]
    [InlineData("System.Byte",  "uint8")]
    public Task AnEnumField_IsListedAndFrozenAtItsOwnWidth(string underlying, string wire) => UiThread.Run(async () =>
    {
        string? listedAs = null, writtenAs = null;
        await using CommandPipe game = await CommandPipe.StartAsync((cmd, args) =>
        {
            if (cmd == "setInstanceField")
            {
                writtenAs = args.GetProperty("type").GetString();
                return Task.FromResult("{\"ok\":true}");
            }
            listedAs = args.GetProperty("fieldType").GetString();
            return Task.FromResult(
                "{\"count\":1,\"limit\":256,\"rows\":[{\"instance\":\"0x1000\",\"fieldAddress\":\"0x1020\",\"value\":2}]}");
        });
        string logs = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using (var logger = new FileLogger(logs))
        {
            WalkedFieldNode node = Node("Game.EnemyState", isEnum: true, underlying: underlying);
            FieldAcrossInstancesViewModel vm = MainWindow.FieldAcrossInstancesOf(
                game.Adapter, logger, "Assembly-CSharp", "Game", "Enemy", node, 0x20, bulkGate: null);
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(underlying, listedAs);
            Assert.Equal("2", Assert.Single(vm.Rows).Value);

            Assert.True(vm.CanFreeze);
            vm.FreezeValueInput = "3";
            vm.IsFrozen = true;
            await UiThread.Until(() => writtenAs is not null, "a write");
            vm.Cleanup();
            Assert.Equal(wire, writtenAs);
        }
        try { Directory.Delete(logs, recursive: true); } catch (IOException) { /* best-effort */ }
    });
}
