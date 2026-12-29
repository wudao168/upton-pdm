using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomDrawingRevisionTests
{
    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.NonStandard)]
    [InlineData(BomKind.Electrical)]
    public async Task PublishedHistoryRespectsLatestEligibleSourceAcrossTrackingAndSummaryIds(BomKind kind)
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var row = Item(Guid.NewGuid(), "W1") with { Kind = kind, SourceDocumentId = null };
        var tracking = Guid.NewGuid();
        var shared = Guid.NewGuid();
        var current = row with { ReleaseTrackingId = tracking, SummaryItemIds = [shared, row.Id] };
        var fromTracking = row with { Id = tracking, ReleaseTrackingId = Guid.NewGuid() };
        var fromSummary = row with { Id = Guid.NewGuid(), SummaryItemIds = [shared], ReleaseTrackingId = Guid.NewGuid(), Unit = "001" };
        // 同一标识只出现在一侧的追踪号、另一侧的汇总成员里时，不能认作同一来源。
        var unrelated = row with { Id = Guid.NewGuid(), ReleaseTrackingId = Guid.NewGuid(), SummaryItemIds = [tracking] };
        ReleasePackage Release(int number, params BomItem[] frozen) => Package(row) with
        {
            Number = $"RP-{number}", PublishedAt = DateTimeOffset.UnixEpoch.AddDays(number),
            StandardBomRevision = $"S-B{number}", NonStandardBomRevision = $"N-B{number}", ElectricalBomRevision = $"E-B{number}",
            StandardBomSnapshot = kind == BomKind.Standard ? frozen : [],
            NonStandardBomSnapshot = kind == BomKind.NonStandard ? frozen : [],
            ElectricalBomSnapshot = kind == BomKind.Electrical ? frozen : []
        };
        var old = Release(1, row);
        var middle = Release(2, fromTracking);
        var latest = Release(3, fromSummary);
        var rejected = Release(4, unrelated, row with { IsManuallyExcluded = true }, row with { IsReleaseExcluded = true },
            row with { IsPendingClassification = true }, row with { Unit = "004" }, row with { DrawingNumber = "其他" });
        var history = new[] { old, rejected, middle, latest, Release(5, row) with { State = ReleasePackageState.Approval } };
        var result = await BomDrawingRevision.CurrentAsync(repository,
            [current, current with { SummaryItemIds = null }, row], default, (row.ProjectId, history));
        Assert.EndsWith("-V3", result[0].BomPublishedVersion);
        Assert.EndsWith("-V2", result[1].BomPublishedVersion);
        Assert.EndsWith("-V1", result[2].BomPublishedVersion);
        var reread = await BomDrawingRevision.CurrentAsync(repository, [current], default, (row.ProjectId, [old]));
        Assert.EndsWith("-V1", Assert.Single(reread).BomPublishedVersion);
    }

    [Fact]
    public async Task SameMaterialRevisionStillKeepsDifferentBomPublicationVersionsSeparate()
    {
        var repository=new InMemoryPdmRepository(TimeProvider.System);
        var first=Item(Guid.NewGuid(),"A") with {Kind=BomKind.Standard,SourceDocumentId=null};
        var next=Guid.NewGuid();var second=first with {Id=next,ReleaseTrackingId=next};
        await repository.CreateReleasePackageAsync(Package(first) with {Scope=ReleaseScope.StandardFormal,StandardBomRevision="S-P-B01",StandardBomSnapshot=[first],NonStandardBomSnapshot=[],PublishedAt=DateTimeOffset.UtcNow.AddDays(-1)},default);
        await repository.CreateReleasePackageAsync(Package(second) with {Scope=ReleaseScope.StandardFormal,StandardBomRevision="S-P-B02",StandardBomSnapshot=[second],NonStandardBomSnapshot=[]},default);
        var current=await BomDrawingRevision.CurrentAsync(repository,[first,second],default);
        Assert.All(current,row=>Assert.Equal("A",row.DisplayRevision));
        Assert.Equal(new[]{"S-P-V01","S-P-V02"},current.Select(row=>row.BomPublishedVersion));
        Assert.Equal(2,BomSummaryProjection.Group(current).Count);
    }
    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.Electrical)]
    public async Task NewSameCodeSourcesDoNotInheritAnotherRowsPublishedBomVersion(BomKind kind)
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var old = Item(Guid.NewGuid(), "W1") with { Kind = kind, SourceDocumentId = null };
        var package = Package(old) with { Scope = kind == BomKind.Standard ? ReleaseScope.StandardFormal : ReleaseScope.ElectricalFormal,
            StandardBomRevision = "S-P-B07", ElectricalBomRevision = "E-P-B07", NonStandardBomSnapshot = [],
            StandardBomSnapshot = kind == BomKind.Standard ? [old] : [], ElectricalBomSnapshot = kind == BomKind.Electrical ? [old] : [] };
        await repository.CreateReleasePackageAsync(package, default);
        var added = new[] { "Manual", "EngineeringKit", "MaterialRelation" }.Select(source =>
        {
            var id = Guid.NewGuid();
            return old with { Id = id, ReleaseTrackingId = id, Source = source };
        }).ToArray();
        var rows = await BomDrawingRevision.CurrentAsync(repository, [old, .. added, old with { Id = Guid.NewGuid() }], default);
        var expected = kind == BomKind.Standard ? "S-P-V07" : "E-P-V07";
        Assert.Equal(expected, rows[0].DisplayRevision);
        Assert.All(rows.Skip(1).Take(3), row => Assert.Equal("未发布", row.DisplayRevision));
        Assert.Equal(expected, rows[^1].DisplayRevision);
        Assert.Equal(old, Assert.Single((await repository.FindReleasePackageAsync(package.Id, default))!.StandardBomSnapshot
            .Concat((await repository.FindReleasePackageAsync(package.Id, default))!.ElectricalBomSnapshot)));
    }
    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardFormal, "S")]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalFormal, "E")]
    public async Task CurrentMaterialRowsUseLatestMatchingPublishedSnapshot(BomKind kind, ReleaseScope scope, string prefix)
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var item = Item(Guid.NewGuid(), "W1") with { Kind = kind, Unit = "001" };
        ReleasePackage Release(string revision, DateTimeOffset time, ReleasePackageState state = ReleasePackageState.Published) => Package(item) with
        {
            Scope = scope, State = state, PublishedAt = time,
            StandardBomRevision = kind == BomKind.Standard ? revision : null,
            ElectricalBomRevision = kind == BomKind.Electrical ? revision : "",
            StandardBomSnapshot = kind == BomKind.Standard ? [item with { Id = Guid.NewGuid(), Unit = "个" }] : [],
            ElectricalBomSnapshot = kind == BomKind.Electrical ? [item with { Id = Guid.NewGuid(), Unit = "个" }] : [], NonStandardBomSnapshot = [], VersionBindings = []
        };
        await repository.CreateReleasePackageAsync(Release($"{prefix}-P700016-2-B03", DateTimeOffset.UtcNow.AddDays(-2)), default);
        var latest = Release($"{prefix}-P700016-2-B06", DateTimeOffset.UtcNow.AddDays(-1));
        await repository.CreateReleasePackageAsync(latest, default);
        await repository.CreateReleasePackageAsync(Release($"{prefix}-P700016-2-B09", DateTimeOffset.UtcNow, ReleasePackageState.Approval), default);
        await repository.CreateReleasePackageAsync(latest with { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid(), StandardBomRevision = "S-OTHER-V99", ElectricalBomRevision = "E-OTHER-V99", PublishedAt = DateTimeOffset.UtcNow }, default);
        var rows = await BomDrawingRevision.CurrentAsync(repository, [item, item with { DrawingNumber = "NEW" }, item with { SourceDocumentId = null, Revision = "A" }], default);
        Assert.Equal($"{prefix}-P700016-2-V06", rows[0].DisplayRevision);
        Assert.Equal("未发布", rows[1].DisplayRevision);
        Assert.Equal("A", rows[2].DisplayRevision);
        Assert.Equal(rows[0].DisplayRevision, BomDrawingRevision.ForPackage(item, latest));
        Assert.Equal("W1", item.Revision);
    }

    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.Electrical)]
    public async Task HistoricalBomMetadataSuppliesVersionWhenPackageRevisionIsMissing(BomKind kind)
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var project = await repository.CreateProjectAsync(new("VERSION-TEST", "版本验证", "admin", "vault", "release"), "admin", default);
        var item = Item(Guid.NewGuid(), "W1") with { ProjectId = project.Id, Kind = kind, SourceDocumentId = null };
        var version = await repository.SaveBomDraftAsync(project.Id, kind, [item], "admin", default);
        await repository.SetBomVersionStateAsync([version.Id], BomVersionState.Released, "admin", DateTimeOffset.UtcNow, default);
        var expected = version.Label.Replace("-B", "-V");
        Assert.Equal(expected, Assert.Single(await BomDrawingRevision.CurrentAsync(repository, [item], default)).DisplayRevision);
        var package = Package(item) with { Scope = kind == BomKind.Standard ? ReleaseScope.StandardFormal : ReleaseScope.ElectricalFormal,
            StandardBomRevision = null, ElectricalBomRevision = "", NonStandardBomSnapshot = [],
            StandardBomSnapshot = kind == BomKind.Standard ? [item] : [], ElectricalBomSnapshot = kind == BomKind.Electrical ? [item] : [],
            StandardBomVersionId = kind == BomKind.Standard ? version.Id : null, ElectricalBomVersionId = kind == BomKind.Electrical ? version.Id : null };
        await repository.CreateReleasePackageAsync(package, default);
        Assert.Equal(expected, Assert.Single(await BomDrawingRevision.CurrentAsync(repository, [item], default)).DisplayRevision);
    }

    [Fact]
    public void StandardItemsWithoutIndependentRevisionUseTheirFrozenBomReleaseVersion()
    {
        var item = Item(Guid.NewGuid(), "W1") with { Kind = BomKind.Standard };
        var package = Package(item) with { Scope = ReleaseScope.StandardSupplement, StandardBomRevision = "S-P700016-2-B03", NonStandardBomSnapshot = [], StandardBomSnapshot = [item], VersionBindings = [] };
        Assert.Equal("S-P700016-2-V03", BomDrawingRevision.ForPackage(item, package));
        Assert.Equal("A", BomDrawingRevision.ForPackage(item with { Revision = "A" }, package));
        using var stream = new MemoryStream(BomWorkbook.Write(BomDrawingRevision.ForPackage([item], package)));
        Assert.Equal("S-P700016-2-V03", Assert.Single(BomWorkbook.Read(stream)).Revision);
        Assert.Equal("W1", item.Revision);
        Assert.Null(item.DisplayRevision);
    }
    [Theory]
    [InlineData("W1", "A-D")]
    [InlineData("W25", "A-D")]
    [InlineData("A", "A")]
    [InlineData("A-W1", "B-D")]
    [InlineData("A-W12", "B-D")]
    [InlineData("B-W2", "C-D")]
    [InlineData("Z-W1", "版次已达 Z（待处理）")]
    [InlineData("Rev-12", "Rev-12")]
    public void BusinessLabelDoesNotTreatEveryArchiveAsANewFormalRevision(string raw, string expected) =>
        Assert.Equal(expected, DrawingRevision.Display(raw));

    [Fact]
    public void CurrentBomUsesOnlyTheFormalPromotionOfItsExactSource()
    {
        var documentId = Guid.NewGuid();
        var work = Version(documentId, "W1");
        var released = Version(documentId, "A") with { SourceVersionId = work.Id };
        var changed = Version(documentId, "A-W1");
        var next = Version(documentId, "B") with { SourceVersionId = changed.Id };
        var item = Item(documentId, "W1");
        Assert.Equal("B", BomDrawingRevision.ForHistory(item, [next, changed, released, work]));
        Assert.Equal("A", BomDrawingRevision.ForHistory(item with { Revision = "A-W1" }, [released, changed, work]));
        Assert.Equal("A", BomDrawingRevision.ForHistory(item, [released with { SourceVersionId = Guid.NewGuid() }, work]));
        Assert.Equal("W1", item.Revision);
    }

    [Theory]
    [InlineData("W3", "A")]
    [InlineData("A-W2", "B")]
    public void PublishedWorkbookUsesFrozenBindingAndPreservesArchiveId(string raw, string formal)
    {
        var item = Item(Guid.NewGuid(), raw);
        var package = Package(item) with { VersionBindings = [new(item.SourceDocumentId!.Value, Guid.NewGuid(), raw, "hash", true, TargetRevision: formal)] };
        var displayed = BomDrawingRevision.ForPackage([item], package);
        using var stream = new MemoryStream(BomWorkbook.Write(displayed));
        Assert.Equal(formal, Assert.Single(BomWorkbook.Read(stream)).Revision);
        Assert.Equal(raw, displayed[0].Revision);
        Assert.Null(item.DisplayRevision);
    }

    [Fact]
    public void LegacyPublishedBomWithoutBindingIsNotGuessedAsA()
    {
        var item = Item(Guid.NewGuid(), "W1");
        Assert.Equal("历史版次待核对", BomDrawingRevision.ForPackage(item, Package(item)));
        var longLead = Package(item) with { Scope = ReleaseScope.NonStandardLongLead };
        Assert.Equal("未发布", BomDrawingRevision.ForPackage(item, longLead));
    }

    [Theory]
    [InlineData("全局/版本")]
    [InlineData("配置:Default/版次")]
    [InlineData("版本")]
    [InlineData("版次")]
    public void ConflictingTitleRevisionStopsPublicationWithoutChangingTheApprovedSource(string property)
    {
        var version = Version(Guid.NewGuid(), "A-W1") with { PropertySnapshot = new Dictionary<string, string?> { [property] = "A" } };
        var error = Assert.Throws<PdmConflictException>(() => BomDrawingRevision.ValidateDrawingProperties(version, "B", "PART.SLDDRW"));
        Assert.Contains("重新存档并审核", error.Message);
        Assert.Equal("A", version.PropertySnapshot[property]);
        BomDrawingRevision.ValidateDrawingProperties(version, "A", "PART.SLDDRW");
    }

    [Theory]
    [InlineData("版本", "Rev01", "A")]
    [InlineData("全局/版本", "REV01", "B")]
    [InlineData("配置:Default/版次", "Rev02", "C")]
    [InlineData("版次", " rev01 ", "A")]
    [InlineData("版本", "Rev001", "B")]
    public void LegacyFrameRevisionDoesNotBlockPublicationOrRewriteTheApprovedSource(string property, string legacy, string target)
    {
        var version = Version(Guid.NewGuid(), "W1") with { PropertySnapshot = new Dictionary<string, string?> { [property] = legacy } };
        BomDrawingRevision.ValidateDrawingProperties(version, target, "FF0002.02-05.SLDDRW");
        Assert.Equal(legacy, version.PropertySnapshot[property]);
        Assert.Equal(RevisionLabel.InitialWork(), version.Revision);
    }

    [Fact]
    public void LegacyFramePropertyDoesNotHideAConflictingLetterRevision()
    {
        var version = Version(Guid.NewGuid(), "W1") with { PropertySnapshot = new Dictionary<string, string?> { ["版本"] = "Rev01", ["版次"] = "B" } };
        Assert.Throws<PdmConflictException>(() => BomDrawingRevision.ValidateDrawingProperties(version, "A", "FF0002.02-05.SLDDRW"));
        BomDrawingRevision.ValidateDrawingProperties(version, "B", "FF0002.02-05.SLDDRW");
        Assert.Equal("Rev01", version.PropertySnapshot["版本"]);
        Assert.Equal("B", version.PropertySnapshot["版次"]);
    }

    [Theory]
    [InlineData("RevA")]
    [InlineData("REV01A")]
    [InlineData("01")]
    public void NonLegacyMismatchesStillBlockPublication(string value)
    {
        var version = Version(Guid.NewGuid(), "W1") with { PropertySnapshot = new Dictionary<string, string?> { ["版本"] = value } };
        Assert.Throws<PdmConflictException>(() => BomDrawingRevision.ValidateDrawingProperties(version, "A", "FF0002.02-05.SLDDRW"));
    }

    [Theory]
    [InlineData("版本", "Global")]
    [InlineData("版本", "Configuration")]
    [InlineData("版本", "Both")]
    [InlineData("版次", "Global")]
    [InlineData("版次", "Configuration")]
    [InlineData("版次", "Both")]
    public void PropertyCardScopeIsNotATitleRevision(string name, string scope)
    {
        var properties = new Dictionary<string, string?>
        {
            [CadPropertyCardSnapshot.SchemaKey] = "1",
            [CadPropertyCardSnapshot.ScopePrefix + name] = scope,
            ["全局/" + name] = ""
        };
        var version = Version(Guid.NewGuid(), "W1") with { PropertySnapshot = properties };

        BomDrawingRevision.ValidateDrawingProperties(version, "A", "700001.00-17.SLDDRW");
        properties["全局/" + name] = "A";
        BomDrawingRevision.ValidateDrawingProperties(version, "A", "700001.00-17.SLDDRW");
        properties["全局/" + name] = "B";
        var error = Assert.Throws<PdmConflictException>(() =>
            BomDrawingRevision.ValidateDrawingProperties(version, "A", "700001.00-17.SLDDRW"));
        Assert.Contains("属性为B", error.Message);
        Assert.Equal(scope, properties[CadPropertyCardSnapshot.ScopePrefix + name]);
    }

    private static BomItem Item(Guid documentId, string raw) => new(Guid.NewGuid(), Guid.NewGuid(), BomKind.NonStandard,
        1, "PART", "底板", 1, "个", "钢", "PART", raw, true) { SourceDocumentId = documentId };

    private static ReleasePackage Package(BomItem item) => new(Guid.NewGuid(), item.ProjectId, "RP-TEST",
        ReleasePackageState.Published, Guid.NewGuid(), "N-V03", "E-V01", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)
        { Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [item] };

    private static DocumentVersion Version(Guid documentId, string raw) => new(Guid.NewGuid(), documentId,
        RevisionLabel.Parse(raw), DrawingRevision.IsWork(raw) ? DocumentVersionStatus.Work : DocumentVersionStatus.Released,
        "source", 1, "hash", "engineer", DateTimeOffset.UtcNow, "test", new Dictionary<string, string?>(), null!, [], [], null, null, null, null);
}
