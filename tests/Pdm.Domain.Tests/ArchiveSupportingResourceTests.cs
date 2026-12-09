using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ArchiveSupportingResourceTests
{
    [Theory]
    [InlineData("H620_外观.STEP")]
    [InlineData("pplastic2.jpg")]
    [InlineData("纹理.PNG")]
    [InlineData("贴图.jpeg")]
    [InlineData("凹凸.bmp")]
    [InlineData("外观.tif")]
    [InlineData("图像.tiff")]
    [InlineData("参数.txt")]
    [InlineData("设计表.xls")]
    [InlineData("设计表.xlsx")]
    [InlineData("设计表.xlsm")]
    [InlineData("来源.stp")]
    [InlineData("来源.iges")]
    [InlineData("来源.igs")]
    [InlineData("来源.x_t")]
    [InlineData("来源.x_b")]
    [InlineData("来源.sat")]
    [InlineData("来源.stl")]
    [InlineData("图纸格式.slddrt")]
    public async Task AuxiliaryResourceReservesAndCommitsWithItsParent(string fileName)
    {
        var (repository, workflow, project) = await Fixture();
        var session = Guid.NewGuid(); var batch = Guid.NewGuid(); var context = new ArchiveRegistrationContext(batch, session, "QA");
        var root = await workflow.RegisterDocumentAsync(new(project.Id, "ROOT", "主图档", "ROOT.SLDASM", DocumentKind.Assembly,
            SourceSha256: new string('A', 64)), "admin", UserRole.Administrator, default, context);
        var resource = await workflow.RegisterDocumentAsync(new(project.Id, Path.GetFileNameWithoutExtension(fileName), "随附资源", fileName,
            DocumentKind.Other, SourceSha256: new string('B', 64)), "admin", UserRole.Administrator, default, context);
        Assert.Empty(await repository.ListDocumentsAsync(project.Id, default));
        Assert.Empty(await repository.ListDocumentVersionsAsync(resource.Id, default));
        var source = ArchiveBatchTests.Node(resource) with { Role = ReferenceRole.ExternalFileDependency };
        var parent = ArchiveBatchTests.Node(root) with { Children = [source], IncludesDesignDependencies = true };
        var main = ArchiveBatchTests.Commit(project, root, parent, 'A', true);
        var auxiliary = ArchiveBatchTests.Commit(project, resource, source, 'B');
        var receipt = await workflow.CheckInBatchAsync(batch, "resource", "admin", UserRole.Administrator, session,
            [new(root.Id, main.File, main.Properties, main.ReferenceSnapshot, "主图与资源", true, null),
             new(resource.Id, auxiliary.File, auxiliary.Properties, auxiliary.ReferenceSnapshot, "随主图保存", false, null)], default);
        Assert.Equal(2, receipt.Results.Count);
        Assert.All(receipt.Results, result => Assert.True(result.VersionCreated));
        var stored = Assert.Single(await repository.ListDocumentVersionsAsync(root.Id, default));
        Assert.Equal(resource.Id, Assert.Single(stored.ReferenceSnapshot.Children).DocumentId);
        Assert.Single(await repository.ListDocumentVersionsAsync(resource.Id, default));
        await workflow.CompleteArchiveBatchFollowupAsync(new(receipt, [root, resource]), default);
        foreach (var kind in new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Unclassified })
            Assert.DoesNotContain(await repository.GetBomAsync(project.Id, kind, default), row => row.SourceDocumentId == resource.Id);
        var replay = await workflow.CheckInBatchAsync(batch, "resource", "admin", UserRole.Administrator, session,
            [new(root.Id, main.File, main.Properties, main.ReferenceSnapshot, "主图与资源", true, null),
             new(resource.Id, auxiliary.File, auxiliary.Properties, auxiliary.ReferenceSnapshot, "随主图保存", false, null)], default);
        Assert.Equal(receipt with { FollowupPending = false }, replay);
        Assert.Single(await repository.ListDocumentVersionsAsync(resource.Id, default));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task HistoricalNativeAssemblyUsesAuxiliaryFilesFromTheExactSelectedPartVersion(
        bool nativeRootInventory, bool explicitRootPin)
    {
        var (repository, workflow, project) = await Fixture(DispatchProxy.Create<IFileStorage, ManifestFiles>());
        var session = Guid.NewGuid();

        Task<PdmDocument> Register(string fileName, DocumentKind kind)
        {
            var name = Path.GetFileNameWithoutExtension(fileName);
            return repository.RegisterDocumentAsync(new(project.Id, name, name, fileName, kind), "admin", default);
        }

        async Task<DocumentVersion> Store(PdmDocument document, DocumentReferenceNode snapshot, char sha, DocumentVersion? prior = null)
        {
            var checkedOut = await repository.CheckoutAsync(document.Id, "admin", session, "QA", DateTimeOffset.UtcNow.AddMinutes(15), null, default);
            var result = await repository.CheckInVersionAsync(document.Id, "admin", session,
                ArchiveBatchTests.Commit(project, checkedOut, snapshot, sha, document.Kind == DocumentKind.Assembly) with { ExpectedVersionId = prior?.Id }, default);
            Assert.True(result.VersionCreated);
            return Assert.IsType<DocumentVersion>(result.Version);
        }

        var root = await Register("ROOT.SLDASM", DocumentKind.Assembly);
        var part = await Register("OWNER.SLDPRT", DocumentKind.Part);
        var source = await Register("imported.stp", DocumentKind.Other);
        var unpinned = await Register("unpinned.stp", DocumentKind.Other);
        var unavailable = await Register("unavailable.stp", DocumentKind.Other);
        var virtualFile = await Register("virtual.stp", DocumentKind.Other);
        var featureOnly = await Register("feature-only.stp", DocumentKind.Other);
        var sourceW1 = await Store(source, ArchiveBatchTests.Node(source), 'A');
        var sourceW2 = await Store(source, ArchiveBatchTests.Node(source), 'B', sourceW1);
        await Store(unpinned, ArchiveBatchTests.Node(unpinned), 'C');
        await Store(unavailable, ArchiveBatchTests.Node(unavailable), 'D');
        var virtualVersion = await Store(virtualFile, ArchiveBatchTests.Node(virtualFile), 'E');
        var featureVersion = await Store(featureOnly, ArchiveBatchTests.Node(featureOnly), 'F');
        var owner = ArchiveBatchTests.Node(part) with { UsesNativeFileInventory = true, IncludesDesignDependencies = true };

        static DocumentReferenceNode NativeAuxiliary(DocumentReferenceNode owningNode, PdmDocument file, RevisionLabel? revision) =>
            ArchiveBatchTests.Node(file) with
            {
                InstancePath = owningNode.InstancePath + "/native-file/" + file.Id.ToString("N"),
                Role = ReferenceRole.ExternalFileDependency,
                Revision = revision
            };

        var partW1 = await Store(part, owner with
        {
            Children =
            [
                NativeAuxiliary(owner, source, sourceW1.Revision),
                NativeAuxiliary(owner, unpinned, null),
                NativeAuxiliary(owner, unavailable, RevisionLabel.Parse("W9")),
                NativeAuxiliary(owner, virtualFile, virtualVersion.Revision) with { Status = ReferenceNodeStatus.Virtual },
                NativeAuxiliary(owner, featureOnly, featureVersion.Revision) with { InstancePath = owner.InstancePath + "/feature-source" }
            ]
        }, 'A');
        var partW2 = await Store(part, owner, 'B', partW1);

        var assembly = ArchiveBatchTests.Node(root) with { UsesNativeFileInventory = nativeRootInventory };
        var partialPart = ArchiveBatchTests.Node(part) with { Revision = partW1.Revision, StructureIndexPending = true };
        var rootW1 = await Store(root, assembly with { Children = [partialPart] }, 'C');
        var rootW2 = await Store(root, assembly with
        {
            Children = explicitRootPin ? [partialPart, NativeAuxiliary(assembly, source, sourceW2.Revision)] : [partialPart]
        }, 'D', rootW1);
        var rootW3 = await Store(root, assembly with { Children = [partialPart with { Revision = partW2.Revision }] }, 'E', rootW2);
        Assert.Equal("W2", rootW2.Revision.Display);
        Assert.Empty(Assert.Single(rootW2.ReferenceSnapshot.Children, child => child.DocumentId == part.Id).Children);

        var historical = await workflow.CreateControlledOpenManifestAsync(root.Id, rootW2.Id, false, false,
            "admin", UserRole.Administrator, default, treeScopeOnly: true, allowMissingComponents: true);
        Assert.Equal(rootW2.Id, historical.RootVersionId);
        Assert.Equal(partW1.Id, Assert.Single(historical.Files, file => file.DocumentId == part.Id).VersionId);
        if (nativeRootInventory)
        {
            var pinnedSource = explicitRootPin ? sourceW2 : sourceW1;
            var auxiliary = Assert.Single(historical.Files, file => file.DocumentId == source.Id);
            Assert.Equal(pinnedSource.Id, auxiliary.VersionId);
            Assert.Equal(pinnedSource.Sha256, auxiliary.Sha256);
            Assert.Equal(3, historical.Files.Count);
        }
        else
        {
            Assert.Equal(2, historical.Files.Count);
        }

        var latest = await workflow.CreateControlledOpenManifestAsync(root.Id, null, false, false,
            "admin", UserRole.Administrator, default, treeScopeOnly: true, allowMissingComponents: true);
        Assert.Equal(rootW3.Id, latest.RootVersionId);
        Assert.Equal(partW2.Id, Assert.Single(latest.Files, file => file.DocumentId == part.Id).VersionId);
        Assert.Equal(2, latest.Files.Count);
    }

    [Theory]
    [InlineData("pplastic2.jpg")]
    [InlineData("来源.step")]
    [InlineData("格式.slddrt")]
    [InlineData("设计表.xlsx")]
    public async Task OrdinaryStandaloneRegistrationIsStillRejected(string fileName)
    {
        var (repository, workflow, project) = await Fixture();
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.RegisterDocumentAsync(
            new(project.Id, "RESOURCE", "资源", fileName, DocumentKind.Other, SourceSha256: new string('A', 64)),
            "admin", UserRole.Administrator, default));
        Assert.Contains("须随主图档整批提交", error.Message);
        Assert.Empty(await repository.ListDocumentsAsync(project.Id, default));
    }

    [Theory]
    [InlineData("脚本.exe")]
    [InlineData("脚本.ps1")]
    [InlineData("未知.bin")]
    public async Task UnknownBatchResourceTypeDoesNotCreateARegistration(string fileName)
    {
        var (repository, workflow, project) = await Fixture();
        var context = new ArchiveRegistrationContext(Guid.NewGuid(), Guid.NewGuid(), "QA");
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.RegisterDocumentAsync(
            new(project.Id, "RESOURCE", "资源", fileName, DocumentKind.Other, SourceSha256: new string('A', 64)),
            "admin", UserRole.Administrator, default, context));
        Assert.Empty(await repository.ListDocumentsAsync(project.Id, default));
    }

    [Fact]
    public async Task InvalidArchiveSessionCannotReserveAnImage()
    {
        var (repository, workflow, project) = await Fixture();
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.RegisterDocumentAsync(
            new(project.Id, "RESOURCE", "资源", "pplastic2.jpg", DocumentKind.Other, SourceSha256: new string('A', 64)),
            "admin", UserRole.Administrator, default, new(Guid.Empty, Guid.Empty, "")));
        Assert.Empty(await repository.ListDocumentsAsync(project.Id, default));
    }

    private static async Task<(InMemoryPdmRepository Repository, PdmWorkflowService Workflow, Project Project)> Fixture(IFileStorage? storage = null)
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        var project = await repository.CreateProjectAsync(new("AUX-" + Guid.NewGuid().ToString("N"), "随附资源", "admin", "vault", "release"), "admin", default);
        return (repository, new(repository, storage ?? DispatchProxy.Create<IFileStorage, ArchiveBatchReadReuseTests.Files>(), null!, TimeProvider.System), project);
    }

    public class ManifestFiles : ArchiveBatchReadReuseTests.Files
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == nameof(IFileStorage.ValidateStoredFileMetadataAsync)
            ? Task.CompletedTask : base.Invoke(method, args);
    }
}
