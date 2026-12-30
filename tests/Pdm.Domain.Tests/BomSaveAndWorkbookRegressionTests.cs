using System.IO.Compression;
using System.Xml.Linq;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomSaveAndWorkbookRegressionTests
{
    private static BomItem Line(Guid project, int number) =>
        new(Guid.NewGuid(), project, BomKind.Electrical, number, $"P{(number - 1) / 2}", "端子 & <电气>", 1.25m,
            "001", null, "装配", "W1", true) { Remark = "第一行\n第二行", DisplayRevision = "E-V01" };

    [Fact]
    public void Stored_row_comparison_checks_persisted_fields_and_ignores_review_metadata()
    {
        var same = typeof(MySqlPdmRepository).GetMethod("SameBomRow",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .CreateDelegate<Func<BomItem, BomItem, bool>>();
        var line = Line(Guid.NewGuid(), 1);
        var stored = line with { ReleaseTrackingId = line.Id };
        Assert.True(same(stored, stored with { }));
        Assert.False(same(stored, stored with { Quantity = stored.Quantity + 1 }));
        Assert.True(same(stored, stored with { ReleaseReviewToken = "已核对" }));
        Assert.True(same(stored, stored with { ReleaseTrackingId = Guid.NewGuid() }));
        var reviewed = stored with
        {
            ReleaseReviewTokens = new Dictionary<Guid, string> { [stored.Id] = "已核对" },
            ReleaseConfirmation = new BomReleaseConfirmation("已核对", "复核人", DateTimeOffset.UnixEpoch, "核对")
        };
        Assert.True(same(stored, reviewed));
        Assert.False(same(stored, reviewed with { Remark = "已修改" }));
        var option = Guid.NewGuid();
        var group = new MaterialRelationAllocationGroup(Guid.NewGuid(), "组", [option]);
        var allocation = new MaterialRelationAllocation(Guid.NewGuid(), "配套", 1, Guid.NewGuid(), 1, [group]);
        var configured = stored with
        {
            InventoryReplacementOriginalMaterialCodes = ["原件", "备选"],
            RelationAllocations = [allocation], EngineeringKitRelationAllocations = [allocation]
        };
        var copy = allocation with { Groups = [group with { OptionIds = [option] }] };
        var equal = configured with
        {
            InventoryReplacementOriginalMaterialCodes = ["原件", "备选"],
            RelationAllocations = [copy], EngineeringKitRelationAllocations = [copy]
        };
        Assert.True(same(configured, equal));
        Assert.False(same(configured, equal with { InventoryReplacementOriginalMaterialCodes = ["备选", "原件"] }));
        Assert.False(same(configured, equal with { RelationAllocations = [copy with { Quantity = 2 }] }));
        Assert.False(same(configured, equal with
        {
            EngineeringKitRelationAllocations = [copy with { Groups = [group with { OptionIds = [Guid.NewGuid()] }] }]
        }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    [InlineData(" [ ] ")]
    [InlineData("null")]
    public void Empty_and_legacy_allocations_still_load(string? json)
    {
        Assert.Empty(ReadAllocations(json));
    }

    [Fact]
    public void Invalid_allocations_are_not_silently_replaced_with_an_empty_list()
    {
        Assert.Throws<System.Text.Json.JsonException>(() => ReadAllocations("[broken"));
        var option = Guid.NewGuid();
        var allocation = new MaterialRelationAllocation(Guid.NewGuid(), "层级", 1, Guid.NewGuid(), 1,
            [new MaterialRelationAllocationGroup(Guid.NewGuid(), "中文分组", [option])]);
        var json = System.Text.Json.JsonSerializer.Serialize(new[] { allocation }, System.Text.Json.JsonSerializerOptions.Web);
        var read = Assert.Single(ReadAllocations(json));
        Assert.Equal(option, Assert.Single(Assert.Single(read.Groups).OptionIds));
    }

    private static MaterialRelationAllocation[] ReadAllocations(string? json) =>
        typeof(MySqlPdmRepository).GetMethod("ReadBomAllocations",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .CreateDelegate<Func<string?, MaterialRelationAllocation[]>>()(json);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(200)]
    public void Project_export_body_matches_full_workbook_and_round_trips(int count)
    {
        var project = Guid.NewGuid();
        var rows = Enumerable.Range(1, count).Select(i => Line(project, i)).ToArray();
        var time = new DateTimeOffset(2026, 12, 30, 9, 12, 0, TimeSpan.FromHours(8));
        var header = new ProjectWorkbookMetadata("电气件BOM", "测试公司", "当前项目", "BOM版本", "E-V01",
            time, [], "项目工程师");
        var context = new BomWorkbookExportContext("电气件BOM", "T-001", "项目", "—", "—", "E-V01",
            "研发", "甲", "乙", [], null, time, Header: header);
        var plain = BomWorkbook.WriteExport(rows, context with { Header = null });
        var expected = ProjectWorkbookHeader.Apply(plain, header with { Notes = "发布日期：未发布" }, 6, 7);
        var actual = BomWorkbook.WriteExport(rows, context, [new("P0", "测试件", "T1", "A", "CAD/1.pdf", "已通过")]);

        static XDocument Sheet(byte[] bytes, int index)
        {
            using var archive = new ZipArchive(new MemoryStream(bytes));
            using var source = archive.GetEntry($"xl/worksheets/sheet{index}.xml")!.Open();
            return XDocument.Load(source);
        }
        Assert.True(XNode.DeepEquals(Sheet(expected, 1), Sheet(actual, 1)));
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var drawing = Sheet(actual, 2);
        Assert.Single(drawing.Descendants(ns + "t"), text => text.Value == "CAD/1.pdf");
        Assert.Equal(8, drawing.Descendants(ns + "row").Count());

        MaterialStockPlan[] stock = [new("E", "O", "P0", 3m, null, true, "001", "个", time)];
        var marked = MaterialStockWorkbook.Apply(actual, stock);
        Assert.True(XNode.DeepEquals(Sheet(MaterialStockWorkbook.Apply(expected, stock), 1), Sheet(marked, 1)));
        if (count == 0) return;
        using var stream = new MemoryStream(marked);
        var imported = BomWorkbook.Read(stream);
        Assert.Equal((count + 1) / 2, imported.Count);
        Assert.Equal(rows.Sum(row => row.Quantity), imported.Sum(row => row.Quantity));
        Assert.All(imported, row => Assert.Equal("W1", row.Revision));
    }

    [Fact]
    public async Task Independent_projects_save_but_only_one_writer_can_use_the_same_snapshot()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var project = Guid.NewGuid();
        var other = Guid.NewGuid();
        const BomKind kind = BomKind.Electrical;
        var start = await repository.ReplaceBomAsync(project, kind, [Line(project, 1)], default);
        var second = await repository.ReplaceBomAsync(other, kind, [Line(other, 1)], default);
        var basis = BomSummaryProjection.Fingerprint(start);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Save(Guid id, BomItem row, string fingerprint)
        {
            await signal.Task;
            try
            {
                await repository.ReplaceBomAsync(id, kind, [row], default, fingerprint);
                return true;
            }
            catch (PdmConflictException) { return false; }
        }
        var firstWriter = Save(project, start[0] with { Quantity = 2 }, basis);
        var secondWriter = Save(project, start[0] with { Quantity = 3 }, basis);
        var independent = Save(other, second[0] with { Quantity = 4 }, BomSummaryProjection.Fingerprint(second));
        signal.SetResult();
        var results = await Task.WhenAll(firstWriter, secondWriter, independent);
        Assert.NotEqual(results[0], results[1]);
        Assert.True(results[2]);
        var current = await repository.GetBomItemsForUpdateAsync(project, kind, default);
        Assert.Equal(results[0] ? 2m : 3m, Assert.Single(current).Quantity);
        Assert.Equal(4m, Assert.Single(await repository.GetBomItemsForUpdateAsync(other, kind, default)).Quantity);
        var fresh = BomSummaryProjection.Fingerprint(current);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            repository.ReplaceBomAsync(project, kind, [], new CancellationToken(true), fresh));
        Assert.Equal(fresh, BomSummaryProjection.Fingerprint(await repository.GetBomItemsForUpdateAsync(project, kind, default)));
        var retried = await repository.ReplaceBomAsync(project, kind, [current[0] with { Quantity = 5 }], default, fresh);
        Assert.Equal(5m, Assert.Single(retried).Quantity);
    }
}
