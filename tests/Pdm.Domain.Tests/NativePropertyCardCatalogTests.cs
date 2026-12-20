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
}
