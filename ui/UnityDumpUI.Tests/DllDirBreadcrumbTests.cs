using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityDumpUI.Core.Services;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class DllDirBreadcrumbTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("discrete-crumb-").FullName;
    private string LocalAppData => Path.Combine(_root, "Local");
    private string CrumbFile => Path.Combine(LocalAppData, "discrete", "dll-dir.txt");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string DllDir(string name, string dll = "Discrete-Mono.dll")
    {
        string dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(dir, dll), "x");
        return dir;
    }

    [Theory]
    [InlineData("Discrete-Mono.dll")]
    [InlineData("Discrete-IL2CPP.dll")]
    public void Write_RecordsTheFolder_AsUtf8WithoutBom(string dll)
    {
        string dir = DllDir("工具 é", dll);
        Assert.True(DllDirBreadcrumb.Write(dir, LocalAppData));
        Assert.Equal(Encoding.UTF8.GetBytes(dir + "\n"), File.ReadAllBytes(CrumbFile));
        Assert.True(Path.IsPathFullyQualified(dir));
    }

    [Fact]
    public void Write_ReplacesAnOlderFolder_AndLeavesNoTempFile()
    {
        Assert.True(DllDirBreadcrumb.Write(DllDir("old"), LocalAppData));
        string dir = DllDir("new");
        Assert.True(DllDirBreadcrumb.Write(dir, LocalAppData));
        Assert.Equal(dir + "\n", File.ReadAllText(CrumbFile));
        Assert.Equal(new[] { CrumbFile }, Directory.GetFiles(Path.GetDirectoryName(CrumbFile)!));
    }

    [Fact]
    public void Write_FolderWithoutABackendDll_KeepsTheRecordedOne()
    {
        string dir = DllDir("old");
        Assert.True(DllDirBreadcrumb.Write(dir, LocalAppData));
        Assert.False(DllDirBreadcrumb.Write(Directory.CreateDirectory(Path.Combine(_root, "dev")).FullName, LocalAppData));
        Assert.False(DllDirBreadcrumb.Write(null, LocalAppData));
        Assert.Equal(dir + "\n", File.ReadAllText(CrumbFile));
    }

    [Fact]
    public void Write_UnwritableTarget_ReturnsFalse()
    {
        File.WriteAllText(LocalAppData, "a file where the folder should be");
        Assert.False(DllDirBreadcrumb.Write(DllDir("d"), LocalAppData));
    }

    [Fact]
    public void FileName_IsTheOneTheLuaSideReads()
    {
        Assert.Contains($"kBreadcrumbFile = \"{DllDirBreadcrumb.FileName}\"",
                        BridgeLuaResources.Read("discrete_utils.lua"));
        Assert.Contains("\\\\discrete\\\\", BridgeLuaResources.Read("discrete_utils.lua").Split('\n')
            .First(l => l.Contains(".. kBreadcrumbFile")));
    }
}
