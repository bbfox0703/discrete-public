// Snapshot rows of closed generic instantiations: the begin-response flags, and
// the class-name split the Inspector handoff relies on.
using System.Text.Json;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class SnapshotGenericClassTests
{
    private static SnapshotBeginResult ParseBegin(string json) =>
        JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.SnapshotBeginResult)!;

    [Fact]
    public void Begin_CarriesGenericAndIncompleteFlags()
    {
        SnapshotBeginResult r = ParseBegin(
            """{ "ok": true, "genericClasses": 37, "genericClassesTruncated": true, "scanIncomplete": true }""");
        Assert.Equal(37, r.GenericClasses);
        Assert.True(r.GenericClassesTruncated);
        Assert.True(r.ScanIncomplete);
    }

    [Fact]
    public void Begin_FromOlderDll_DefaultsToNothingMissing()
    {
        SnapshotBeginResult r = ParseBegin("""{ "ok": true }""");
        Assert.Equal(0, r.GenericClasses);
        Assert.False(r.GenericClassesTruncated);
        Assert.False(r.ScanIncomplete);
    }

    [Theory]
    [InlineData("Game.Player", "Game", "Player")]
    [InlineData("Player", "", "Player")]
    [InlineData("Game.Core.Outer/Inner", "Game.Core", "Outer/Inner")]
    [InlineData("Game.Pool`1<Game.Bullet>", "Game", "Pool`1<Game.Bullet>")]
    [InlineData("Pool`1<Game.Bullet>", "", "Pool`1<Game.Bullet>")]
    [InlineData("Game.Outer/<Run>d__1", "Game", "Outer/<Run>d__1")]
    [InlineData("<Module>", "", "<Module>")]
    public void SplitClassDisplay_KeepsTypeArgumentsInTheName(string display, string ns, string name)
    {
        Assert.Equal((ns, name), MainWindowViewModel.SplitClassDisplay(display));
    }
}
