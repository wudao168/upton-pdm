using Upton.Pdm.SolidWorks;
using Xunit;

namespace Pdm.Domain.Tests;

public sealed class NativePropertyCardCatalogTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    [Fact]
    public void OnlyConfiguredLocationsAreUsedAndReread()
    {
        var current = root.CreateSubdirectory("当前");
        var old = root.CreateSubdirectory("原目录");
        var errors = new List<Exception>();
        foreach (var name in new[] { "零件模板.prtprp", "装配体模板.asmprp", "工程图模板.drwprp", "说明.txt" })
            File.WriteAllText(Path.Combine(current.FullName, name), "");
        File.WriteAllText(Path.Combine(old.FullName, "part.prtprp"), "");
        var found = NativePropertyCardCatalog.Discover(current.FullName + ";" + current.FullName, errors.Add);
        Assert.Equal(3, found.Length);
        Assert.All(found, path => Assert.Equal(current.FullName, Path.GetDirectoryName(path)));
        Assert.Single(NativePropertyCardCatalog.Discover(old.FullName, errors.Add));
        Assert.Empty(NativePropertyCardCatalog.Discover("", errors.Add));
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("零件模板.prtprp")]
    [InlineData("装配体模板.asmprp")]
    [InlineData("工程图模板.drwprp")]
    public void BareNameUsesSearchOrderAndFullPathCannotMasqueradeAsAnotherCard(string file)
    {
        var first = root.CreateSubdirectory("T2");
        var second = root.CreateSubdirectory("T1");
        var path = Path.Combine(first.FullName, file);
        var other = Path.Combine(second.FullName, file);
        File.WriteAllText(path, "");
        File.WriteAllText(other, "");
        var found = NativePropertyCardCatalog.Discover(first.FullName + ";" + second.FullName, null);
        Assert.Equal(path, Assert.Single(found));
        Assert.Equal(path, NativePropertyCardCatalog.Resolve(found, ""));
        Assert.Equal(path, NativePropertyCardCatalog.Resolve(found, file));
        Assert.Null(NativePropertyCardCatalog.Resolve(found, other));
        Assert.True(NativePropertyCardCatalog.Matches(path, file.ToUpperInvariant()));
        Assert.True(NativePropertyCardCatalog.Matches(path, path));
        Assert.False(NativePropertyCardCatalog.Matches(path, other));
        Assert.False(NativePropertyCardCatalog.Matches(path, ""));
    }

    [Fact]
    public void NoGuessForAmbiguousOrObsoleteCard()
    {
        var choices = new[] { "part.prtprp", "零件模板.prtprp" };
        Assert.Null(NativePropertyCardCatalog.Resolve(choices, ""));
        Assert.Null(NativePropertyCardCatalog.Resolve(choices, "旧.prtprp"));
        Assert.Equal(choices[1], NativePropertyCardCatalog.Resolve(choices, choices[1]));
    }

    [Theory]
    [InlineData("UPLM装配体.asmprp", "UPLM装配体")]
    [InlineData("零件模板.prtprp", "零件模板")]
    [InlineData("新版工程图.drwprp", "新版工程图")]
    [InlineData("外购件.prtprp", "外购件")]
    public void DisplayNamePreservesNativeBinding(string fileName, string displayName)
    {
        var path = Path.Combine(root.FullName, fileName);
        File.WriteAllText(path, "");
        var files = NativePropertyCardCatalog.Discover(root.FullName, null);
        Assert.Equal(displayName, NativePropertyCardCatalog.DisplayName(Assert.Single(files)));
        Assert.Equal(path, NativePropertyCardCatalog.Resolve(files, fileName));
        Assert.True(NativePropertyCardCatalog.Matches(path, fileName));
        Assert.Null(NativePropertyCardCatalog.Resolve(files, displayName));
        Assert.False(NativePropertyCardCatalog.Matches(path, displayName));
    }

    [Theory]
    [InlineData("asmprp")]
    [InlineData("prtprp")]
    [InlineData("drwprp")]
    public void RenamedSingleCardServesOldNameWithoutAddingAnotherFile(string extension)
    {
        var oldName = "旧属性卡." + extension;
        var oldPath = Path.Combine(root.FullName, oldName);
        var renamed = Path.Combine(root.FullName, "新属性卡." + extension);
        File.WriteAllText(oldPath, "原字段");
        File.Move(oldPath, renamed);
        var discovered = NativePropertyCardCatalog.Discover(root.FullName, null);
        Assert.Equal(renamed, Assert.Single(discovered));
        Assert.Equal(renamed, NativePropertyCardCatalog.ResolveForDocument(discovered, oldName));
        Assert.Equal(renamed, NativePropertyCardCatalog.ResolveForDocument(discovered, oldPath));
        Assert.Equal("新属性卡", NativePropertyCardCatalog.DisplayName(renamed));
        Assert.False(NativePropertyCardCatalog.Matches(renamed, oldName));
        Assert.Null(NativePropertyCardCatalog.ResolveForDocument(discovered, "外部卡.other"));
        Assert.Null(NativePropertyCardCatalog.ResolveForDocument(discovered, Path.Combine(root.FullName, "另一目录", oldName)));
        File.WriteAllText(renamed, "更新字段");
        Assert.Equal("更新字段", File.ReadAllText(NativePropertyCardCatalog.ResolveForDocument(discovered, oldName)!));
    }

    [Fact]
    public void ExistingReferenceWinsAndAmbiguousReplacementIsNotInferred()
    {
        var first = Path.Combine(root.FullName, "一.prtprp");
        var second = Path.Combine(root.FullName, "二.prtprp");
        Assert.Equal(first, NativePropertyCardCatalog.ResolveForDocument(new[] { first, second }, "一.prtprp"));
        Assert.Null(NativePropertyCardCatalog.ResolveForDocument(new[] { first, second }, "旧.prtprp"));
        File.WriteAllText(first, "仍有原属性卡");
        Assert.Null(NativePropertyCardCatalog.ResolveForDocument(new[] { second }, first));
    }
}
