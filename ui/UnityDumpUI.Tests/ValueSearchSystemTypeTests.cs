// ValueSearchSystemTypeTests — which rows "Ignore system assemblies" hides: engine and
// framework types, and no game class whose own name begins like one of them.

using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class ValueSearchSystemTypeTests
{
    [Theory]
    [InlineData("Unity")]
    [InlineData("Unity.Burst")]
    [InlineData("UnityEngine.UI")]
    [InlineData("UnityEditor")]
    [InlineData("UnityEditor.CoreModule")]
    [InlineData("UnityEngineInternal")]
    [InlineData("spine-csharp")]
    [InlineData("TMPro")]
    public void EngineAndFrameworkNames(string name)
        => Assert.True(ValueSearchViewModel.IsSystemName(name));

    [Theory]
    [InlineData("SystemManager")]
    [InlineData("Systems.Inventory")]
    [InlineData("MonoPlayer")]
    [InlineData("SpineBreaker")]
    public void NamesThatOnlyBeginLikeOne(string name)
        => Assert.False(ValueSearchViewModel.IsSystemName(name));

    [Theory]
    [InlineData("Assembly-CSharp", "", "SystemManager", false)]
    [InlineData("Assembly-CSharp", "", "MonoPlayer", false)]
    [InlineData("Assembly-CSharp", "", "Spine", false)]
    [InlineData("", "", "MonoPlayer", false)]
    [InlineData("", "", "System.Collections.Hashtable", true)]
    [InlineData("", "System.Collections", "Hashtable", true)]
    [InlineData("Assembly-CSharp", "Cinemachine", "CinemachineBrain", true)]
    [InlineData("UnityEngine.CoreModule", "", "Anything", true)]
    public void Rows(string assembly, string ns, string cls, bool hidden)
    {
        var single = new ValueSearchRow(new ValueScanCandidate
        {
            Address = "0x1", Assembly = assembly, Namespace = ns, Class = cls,
        });
        Assert.Equal(hidden, ValueSearchViewModel.IsSystemRow(single));
    }
}
