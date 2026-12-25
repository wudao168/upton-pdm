using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class WorkingReferenceTreeRegressionTests
{
    [Fact]
    public void RepeatedAssemblyKeepsNestedEmbeddedOccurrencesWithoutIndependentVersions()
    {
        var work = RevisionLabel.InitialWork();
        var box = Node("BOX", work);
        DocumentReferenceNode Instance(int index)
        {
            var path = $"ROOT/BOX-{index}";
            var embedded = Node("INSERT", work) with {
                Status = ReferenceNodeStatus.Virtual, DocumentId = null, Revision = null,
                InstancePath = $"{path}/BOX-{index}/INSERT-1"
            };
            var part = embedded with { NodeId = Guid.NewGuid(), Kind = DocumentKind.Part, FileName = "PIN.SLDPRT",
                InstancePath = $"{embedded.InstancePath}/BOX-{index}/INSERT-1/PIN-1" };
            return box with { NodeId = Guid.NewGuid(), InstancePath = path,
                Children = [embedded with { Children = [part] }] };
        }
        var first = Instance(1);
        var second = Instance(2);
        var root = Node("ROOT", work) with { Children = [first, second] };
        var resolved = WorkingReferenceTree.Resolve(root, new Dictionary<Guid, DocumentReferenceNode> { [box.DocumentId!.Value] = first });
        var expected = second.Children.Single();
        var actual = resolved.Children[1].Children.Single();
        Assert.Equal(expected.NodeId, actual.NodeId);
        Assert.Equal(expected.Children.Single().NodeId, actual.Children.Single().NodeId);
        Assert.Equal(expected.Children.Single().InstancePath, actual.Children.Single().InstancePath);
        Assert.Null(actual.Children.Single().DocumentId);
    }

    [Fact]
    public void RepeatedNativeSubassembliesKeepTheirOwnNestedSelectionPathsAndNodeIds()
    {
        var work = RevisionLabel.InitialWork();
        var part = Node("SCREW", work) with { Kind = DocumentKind.Part, FileName = "SCREW.SLDPRT" };
        var box = Node("BOX", work);
        DocumentReferenceNode Instance(int index)
        {
            var name = $"FRAME-1/BOX-{index}";
            var path = $"ROOT/FRAME-1/{name}";
            return box with { NodeId = Guid.NewGuid(), InstancePath = path, Children = [
                part with { NodeId = Guid.NewGuid(), InstancePath = $"{path}/{name}/SCREW-1" },
                part with { NodeId = Guid.NewGuid(), InstancePath = $"{path}/{name}/SCREW-2" }
            ] };
        }
        var first = Instance(2);
        var second = Instance(3);
        var frame = Node("FRAME", work) with { InstancePath = "ROOT/FRAME-1", Children = [first, second] };
        var root = Node("ROOT", work) with { Children = [frame] };
        var designs = new Dictionary<Guid, DocumentReferenceNode>
        {
            [root.DocumentId!.Value] = root,
            [box.DocumentId!.Value] = first with { Children = [
                first.Children[1] with { IsExcludedFromBom = true }, first.Children[0]
            ] }
        };
        var result = WorkingReferenceTree.Resolve(root, designs);
        var children = result.Children.Single().Children.SelectMany(x => x.Children).ToArray();
        Assert.Equal(4, children.Select(c => c.NodeId).Distinct().Count());
        Assert.Equal(second.Children[1].InstancePath, children[2].InstancePath);
        Assert.Equal(second.Children[1].NodeId, children[2].NodeId);
        Assert.True(children[2].IsExcludedFromBom);
        Assert.False(children[3].IsExcludedFromBom);
        Assert.False(second.Children[1].IsExcludedFromBom);

        var stale = result.Children[0].Children[1] with { Children = children.Take(2).Select(c => c with {
            InstancePath = second.InstancePath + c.InstancePath[first.InstancePath.Length..]
        }).ToArray() };
        var old = result with { Children = [frame with { Children = [result.Children[0].Children[0], stale] }] };
        var original = new CadReferenceSnapshot(Guid.NewGuid(), Guid.NewGuid(), root.DocumentId.Value, DateTimeOffset.UtcNow, "qa", old, "old");
        var refreshed = WorkingReferenceTree.Refresh(original, designs, DateTimeOffset.UtcNow, "qa");
        Assert.NotSame(original, refreshed);
        Assert.Equal(children[2].InstancePath, refreshed.Root.Children[0].Children[1].Children[0].InstancePath);
        Assert.Same(refreshed, WorkingReferenceTree.Refresh(refreshed, designs, DateTimeOffset.UtcNow, "qa"));
    }

    [Fact]
    public void SameRevisionKeepsCapturedOccurrencesInsteadOfReintroducingLegacyParentDependency()
    {
        var root = Node("ROOT", RevisionLabel.Released('A'));
        var part = Node("PART", RevisionLabel.InitialWork()) with { Kind = DocumentKind.Part };
        var child = Node("CHILD", RevisionLabel.Released('A')) with { Children = [part] };
        root = root with { Children = [child] };
        var legacy = child with { Children = [part, root with { Configuration = "", Children = [] }] };

        var result = WorkingReferenceTree.Resolve(root, new Dictionary<Guid, DocumentReferenceNode>
        {
            [root.DocumentId!.Value] = root, [child.DocumentId!.Value] = legacy,
            [part.DocumentId!.Value] = part with { Revision = part.Revision!.Value.NextWork() }
        });

        var resolvedPart = Assert.Single(Assert.Single(result.Children).Children);
        Assert.Equal(part.DocumentId, resolvedPart.DocumentId);
        Assert.Equal("W2", resolvedPart.Revision!.Value.Display);
        Assert.Equal(2, legacy.Children.Count);
        Assert.Single(child.Children);
    }

    [Fact]
    public void NewRevisionUsesNewChildrenAndKeepsBothSiblingOccurrences()
    {
        var child = Node("CHILD", RevisionLabel.InitialWork());
        var added = Node("NEW", RevisionLabel.InitialWork()) with { Kind = DocumentKind.Part };
        var latest = child with { Revision = child.Revision!.Value.NextWork(), Children = [added] };
        var root = Node("ROOT", RevisionLabel.InitialWork()) with
        {
            Children = [child with { InstancePath = "ROOT/CHILD-1" }, child with { InstancePath = "ROOT/CHILD-2" }]
        };

        var result = WorkingReferenceTree.Resolve(root, new Dictionary<Guid, DocumentReferenceNode> { [child.DocumentId!.Value] = latest });

        Assert.Equal(2, result.Children.Count);
        Assert.All(result.Children, item => { Assert.Equal("W2", item.Revision!.Value.Display); Assert.Equal(added.DocumentId, Assert.Single(item.Children).DocumentId); });
        Assert.NotEqual(result.Children[0].Children[0].InstancePath, result.Children[1].Children[0].InstancePath);
    }

    [Fact]
    public void ActualCycleInNewRevisionIsStillRejected()
    {
        var root = Node("ROOT", RevisionLabel.InitialWork());
        var child = Node("CHILD", RevisionLabel.InitialWork());
        root = root with { Children = [child] };
        var latest = child with { Revision = child.Revision!.Value.NextWork(), Children = [root with { Children = [] }] };
        Assert.Throws<InvalidOperationException>(() => WorkingReferenceTree.Resolve(root,
            new Dictionary<Guid, DocumentReferenceNode> { [child.DocumentId!.Value] = latest }));
    }

    [Fact]
    public void SameRevisionPendingMetadataStillRefreshesWithoutReplacingStructure()
    {
        var child = Node("CHILD", RevisionLabel.InitialWork());
        var root = Node("ROOT", RevisionLabel.InitialWork()) with { Children = [child] };
        var pending = root with { StructureIndexPending = true };
        Assert.True(WorkingReferenceTree.Resolve(root, new Dictionary<Guid, DocumentReferenceNode> { [root.DocumentId!.Value] = pending }).StructureIndexPending);
        Assert.False(WorkingReferenceTree.Resolve(pending, new Dictionary<Guid, DocumentReferenceNode> { [root.DocumentId!.Value] = root }).StructureIndexPending);
    }

    [Fact]
    public void CompletedIndexAtSameRevisionSuppliesItsNewlyVerifiedChildren()
    {
        var pending = Node("ROOT", RevisionLabel.InitialWork()) with { StructureIndexPending = true };
        var child = Node("CHILD", RevisionLabel.InitialWork());
        var complete = pending with { StructureIndexPending = false, Children = [child] };
        var result = WorkingReferenceTree.Resolve(pending, new Dictionary<Guid, DocumentReferenceNode> { [pending.DocumentId!.Value] = complete });
        Assert.False(result.StructureIndexPending);
        Assert.Equal(child.DocumentId, Assert.Single(result.Children).DocumentId);
    }

    [Fact]
    public void ActualCycleAlreadyPresentInCapturedOccurrencesIsStillRejected()
    {
        var root = Node("ROOT", RevisionLabel.InitialWork());
        var child = Node("CHILD", RevisionLabel.InitialWork()) with { Children = [root] };
        root = root with { Children = [child] };
        Assert.Throws<InvalidOperationException>(() => WorkingReferenceTree.Resolve(root,
            new Dictionary<Guid, DocumentReferenceNode> { [root.DocumentId!.Value] = root }));
    }

    [Fact]
    public void SameRevisionValidIndexEnrichmentIsPreserved()
    {
        var child = Node("CHILD", RevisionLabel.InitialWork());
        var part = Node("PART", RevisionLabel.InitialWork()) with { Kind = DocumentKind.Part };
        var root = Node("ROOT", RevisionLabel.InitialWork()) with { Children = [child] };
        var completeChild = child with { Children = [part] };
        var result = WorkingReferenceTree.Resolve(root,
            new Dictionary<Guid, DocumentReferenceNode> { [child.DocumentId!.Value] = completeChild });
        Assert.Equal(part.DocumentId, Assert.Single(Assert.Single(result.Children).Children).DocumentId);
    }

    [Fact]
    public void VerifiedNativeCycleAtSameRevisionIsStillRejected()
    {
        var root = Node("ROOT", RevisionLabel.InitialWork());
        var child = Node("CHILD", RevisionLabel.InitialWork());
        root = root with { Children = [child] };
        var invalid = child with { UsesNativeFileInventory = true, Children = [root with { Children = [] }] };
        Assert.Throws<InvalidOperationException>(() => WorkingReferenceTree.Resolve(root,
            new Dictionary<Guid, DocumentReferenceNode> { [child.DocumentId!.Value] = invalid }));
    }

    [Fact]
    public void LegacyParentContextDoesNotDiscardOtherValidIndexEnrichment()
    {
        var root = Node("ROOT", RevisionLabel.InitialWork());
        var oldPart = Node("OLD", RevisionLabel.InitialWork()) with { Kind = DocumentKind.Part };
        var addedPart = Node("FOUND", RevisionLabel.InitialWork()) with { Kind = DocumentKind.Part };
        var child = Node("CHILD", RevisionLabel.InitialWork()) with { Children = [oldPart] };
        root = root with { Children = [child] };
        var legacy = child with { Children = [oldPart, root with { Configuration = "", Children = [] }, addedPart] };
        var result = WorkingReferenceTree.Resolve(root,
            new Dictionary<Guid, DocumentReferenceNode> { [child.DocumentId!.Value] = legacy });
        Assert.Equal([oldPart.DocumentId, addedPart.DocumentId], Assert.Single(result.Children).Children.Select(node => node.DocumentId));
    }

    [Fact]
    public void LegacySelfReferenceIsNeverTreatedAsParentContext()
    {
        var root = Node("ROOT", RevisionLabel.InitialWork());
        var invalid = root with { Children = [root with { Configuration = "" }] };
        Assert.Throws<InvalidOperationException>(() => WorkingReferenceTree.Resolve(root,
            new Dictionary<Guid, DocumentReferenceNode> { [root.DocumentId!.Value] = invalid }));
    }

    [Fact]
    public void ParentOverlayCannotReintroduceBareAncestorContextThroughAnOlderOccurrence()
    {
        var root = Node("ROOT", RevisionLabel.Released('A').NextWork());
        var part = Node("PART", RevisionLabel.InitialWork()) with { Kind = DocumentKind.Part };
        var added = Node("FOUND", RevisionLabel.InitialWork()) with { Kind = DocumentKind.Part };
        var child = Node("CHILD", RevisionLabel.Released('A')) with { Children = [part] };
        var parent = Node("PARENT", RevisionLabel.Released('A')) with { Children = [child] };
        root = root with { Children = [parent] };
        var context = root with { Configuration = "", InstancePath = "PARENT/CHILD/ROOT", Children = [] };
        var oldOccurrence = child with { Revision = RevisionLabel.InitialWork(), Children = [part, context] };
        var result = WorkingReferenceTree.Resolve(root, new Dictionary<Guid, DocumentReferenceNode>
        {
            [parent.DocumentId!.Value] = parent with { Children = [oldOccurrence] },
            [child.DocumentId!.Value] = child with { Children = [part, context, added] }
        });

        var resolved = Assert.Single(Assert.Single(result.Children).Children);
        Assert.Equal(child.Revision, resolved.Revision);
        Assert.Equal([part.DocumentId, added.DocumentId], resolved.Children.Select(node => node.DocumentId));
        Assert.Equal(2, oldOccurrence.Children.Count);
    }

    [Theory]
    [InlineData(false, "Default", "CHILD/ROOT")]
    [InlineData(false, "", "CHILD/ROOT-1")]
    [InlineData(true, "", "CHILD/ROOT")]
    public void RealAncestorCyclesDoNotMatchLegacyBareUnconfiguredContext(bool native, string configuration, string instancePath)
    {
        var root = Node("ROOT", RevisionLabel.InitialWork());
        var child = Node("CHILD", RevisionLabel.InitialWork());
        root = root with { Children = [child] };
        var edge = root with { Configuration = configuration, InstancePath = instancePath, Children = [] };
        var invalid = child with { UsesNativeFileInventory = native, Children = [edge] };
        Assert.Throws<InvalidOperationException>(() => WorkingReferenceTree.Resolve(root,
            new Dictionary<Guid, DocumentReferenceNode> { [child.DocumentId!.Value] = invalid }));
    }

    [Fact]
    public void NonComponentAncestorDependenciesArePreserved()
    {
        var root = Node("ROOT", RevisionLabel.InitialWork());
        var child = Node("CHILD", RevisionLabel.InitialWork());
        root = root with { Children = [child] };
        var dependency = root with { Configuration = "", Role = ReferenceRole.ExternalFileDependency, Children = [] };
        var result = WorkingReferenceTree.Resolve(root,
            new Dictionary<Guid, DocumentReferenceNode> { [child.DocumentId!.Value] = child with { Children = [dependency] } });
        var resolved = Assert.Single(Assert.Single(result.Children).Children);
        Assert.Equal(dependency.DocumentId, resolved.DocumentId);
        Assert.Equal(ReferenceRole.ExternalFileDependency, resolved.Role);
        Assert.Equal("ROOT", dependency.InstancePath);
    }

    private static DocumentReferenceNode Node(string name, RevisionLabel revision) => new(Guid.NewGuid(), Guid.NewGuid(),
        name, name + ".SLDASM", name, DocumentKind.Assembly, "Default", 1, ReferenceNodeStatus.Normal, revision, null, []);
}
