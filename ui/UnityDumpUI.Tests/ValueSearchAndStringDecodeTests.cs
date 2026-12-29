// ValueSearchAndStringDecodeTests — offline coverage for
// ValueSearchViewModel.IsSystemName / IsSystemRow, the "ignore system assemblies"
// predicate driving the results-grid filter.
//
// Pure functions, no VM state / no pipe — safe to run in the xUnit harness.

using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class ValueSearchSystemFilterTests
{
    [Theory]
    [InlineData("UnityEngine.CoreModule")]
    [InlineData("UnityEngine")]
    [InlineData("System")]
    [InlineData("System.Collections")]
    [InlineData("mscorlib")]
    [InlineData("netstandard")]
    [InlineData("Mono.Security")]
    [InlineData("Cinemachine")]
    [InlineData("Newtonsoft.Json")]
    public void IsSystemName_FlagsEngineAndFramework(string name)
        => Assert.True(ValueSearchViewModel.IsSystemName(name));

    [Theory]
    [InlineData("Assembly-CSharp")]
    [InlineData("CharacterData")]
    [InlineData("MainGame.PlayerState")]
    [InlineData("")]
    [InlineData(null)]
    public void IsSystemName_LeavesGameCode(string? name)
        => Assert.False(ValueSearchViewModel.IsSystemName(name));

    [Fact]
    public void IsSystemRow_CatchesNamespacedEngineTypeWithBlankAssembly()
    {
        // Mirrors the screenshot: namespace/class carries "Cinemachine.*"
        // even when the Assembly column is blank.
        var c = new ValueScanCandidate
        {
            Address   = "0x1",
            Assembly  = "",
            Namespace = "Cinemachine",
            Class     = "CinemachineBrain",
        };
        Assert.True(ValueSearchViewModel.IsSystemRow(new ValueSearchRow(c)));
    }

    [Fact]
    public void IsSystemRow_KeepsGameClass()
    {
        var c = new ValueScanCandidate
        {
            Address   = "0x1",
            Assembly  = "Assembly-CSharp",
            Namespace = "",
            Class     = "CharacterData",
        };
        Assert.False(ValueSearchViewModel.IsSystemRow(new ValueSearchRow(c)));
    }
}
