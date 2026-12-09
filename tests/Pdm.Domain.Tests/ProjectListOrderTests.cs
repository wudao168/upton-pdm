using Upton.Pdm.Domain;
using Xunit;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProjectListOrderTests
{
    [Fact]
    public void SortsMainProjectsNaturallyAndKeepsChildrenInInitiationSequence()
    {
        var older = Entry("P9");
        var newer = Entry("P10");
        var firstChild = Entry("P10-10") with { ParentProjectId = newer.Id, ChildSequence = 1 };
        var secondChild = Entry("P10-2") with { ParentProjectId = newer.Id, ChildSequence = 2 };
        var descendant = Entry("P10-2-1") with { ParentProjectId = secondChild.Id, RootProjectId = newer.Id, ChildSequence = 1 };
        var childWithoutVisibleParent = Entry("P8-1") with { ParentProjectId = Guid.NewGuid(), ChildSequence = 1 };

        var sorted = ProjectListOrder.Sort([older, descendant, secondChild, childWithoutVisibleParent, newer, firstChild]);

        Assert.Equal(new[] { newer, firstChild, secondChild, descendant, older, childWithoutVisibleParent }, sorted);
    }

    [Theory]
    [InlineData("P700010", "P700009")]
    [InlineData("P10", "p9")]
    [InlineData("P10-10", "P10-2")]
    [InlineData("P1000000000000000000000", "P9")]
    public void ComparesWholeDigitRuns(string larger, string smaller) =>
        Assert.True(ProjectCodeOrder.Descending.Compare(larger, smaller) < 0);

    private static Project Entry(string code) => new(Guid.NewGuid(), code, code, "owner", "", "", true);
}
