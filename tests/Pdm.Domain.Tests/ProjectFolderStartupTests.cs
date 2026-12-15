using Upton.Pdm.Application;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProjectFolderStartupTests
{
    [Fact]
    public async Task DefaultCheckKeepsEachRootOnceAndSkipsItsChildren()
    {
        IPdmRepository repository = BusinessTestRepository.Create(TimeProvider.System);
        var root = await repository.CreateNumberedProjectAsync(new(
            Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "启动目录测试", null,
            new DateOnly(2026, 8, 14), 1, "engineer",
            Path.Combine(AppContext.BaseDirectory, "vault"), Path.Combine(AppContext.BaseDirectory, "release")), default);
        var child = await repository.CreateSubprojectAsync(new(root.Id, "子项目", null, 1), default);
        var expected = (await repository.ListProjectHeadersAsync(default))
            .Where(project => project.ParentProjectId is null).Select(project => project.Id).ToArray();

        var (count, pending) = await repository.CheckProjectFolderTreesAsync(default);

        Assert.Equal(expected.Length, count);
        Assert.Equal(expected, pending);
        Assert.Contains(root.Id, pending);
        Assert.DoesNotContain(child.Id, pending);
    }

    [Fact]
    public async Task CancelledStartupStopsBeforeCheckingRoots()
    {
        IPdmRepository repository = BusinessTestRepository.Create(TimeProvider.System);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => repository.CheckProjectFolderTreesAsync(new CancellationToken(true)));
    }
}
