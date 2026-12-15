using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProjectCountCheckpointTests
{
    [Fact]
    public async Task ActiveDocumentIndexMigrationCoversCountsWithoutChangingUniquenessOrBlockingWrites()
    {
        var assembly = typeof(MySqlMigrationRunner).Assembly;
        var name = Assert.Single(assembly.GetManifestResourceNames(), n =>
            n.EndsWith(".Migrations.254_project_active_document_counts.sql", StringComparison.Ordinal));
        await using var stream = assembly.GetManifestResourceStream(name);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var sql = await reader.ReadToEndAsync();
        Assert.Contains("table_name='document' AND index_name='ix_document_project_active_counts'", sql);
        Assert.Contains("ALTER TABLE document ADD INDEX ix_document_project_active_counts", sql);
        Assert.Contains("(project_id,deleted_at,purged_at,kind,file_name)", sql);
        Assert.Contains("ALGORITHM=INPLACE, LOCK=NONE", sql);
    }

    private static DocumentReferenceNode Node(string file, string path, Guid? id, DocumentKind kind,
        params DocumentReferenceNode[] children) => new(Guid.NewGuid(), id, path, file, file, kind, "默认", 1,
            ReferenceNodeStatus.Normal, null, null, children);

    [Fact]
    public void MinimalProjectionMatchesFullTreeForSiblingsRelatedDrawingsAndStandaloneFiles()
    {
        var project = Guid.NewGuid();
        var sibling = Guid.NewGuid();
        var part = new ProjectReferenceDocumentCounts.Document(Guid.NewGuid(), sibling, "夹具.SLDPRT", DocumentKind.Part);
        var drawing = new ProjectReferenceDocumentCounts.Document(Guid.NewGuid(), sibling, "夹具.SLDDRW", DocumentKind.Drawing);
        var loose = new ProjectReferenceDocumentCounts.Document(Guid.NewGuid(), project, "无引用.SLDPRT", DocumentKind.Part);
        var root = Node("总装.SLDASM", "", Guid.NewGuid(), DocumentKind.Assembly,
            Node(@"C:\夹具.sldprt", "零件-1", null, DocumentKind.Part),
            Node("重复.SLDPRT", " 零件-1 ", Guid.NewGuid(), DocumentKind.Part),
            Node("夹具.SLDPRT", "零件-2", part.Id, DocumentKind.Part));
        var documents = new[] { part, drawing, loose };
        DocumentModelDrawingRelation[] relations = [new(part.Id, drawing.Id)];
        var family = new ProjectReferenceDocumentCounts.Family(documents, relations);
        foreach (var id in new[] { project, sibling })
        {
            var expected = ProjectReferenceDocumentCounts.Count(root, id, documents, relations);
            Assert.Equal(id == project ? (4, 3, 1) : (3, 2, 1), expected);
            Assert.Equal(expected, family.CountSnapshot(JsonSerializer.SerializeToUtf8Bytes(root, JsonSerializerOptions.Web), id));
            Assert.Equal(expected, family.CountSnapshot(JsonSerializer.SerializeToUtf8Bytes(root), id));
        }
        Assert.Throws<JsonException>(() => family.CountSnapshot("{}"u8, project));
        Assert.Throws<InvalidDataException>(() => family.CountSnapshot("null"u8, project));
    }

    [Fact]
    public async Task ProtectedCountsAreScopedRejectTamperingAndKeepTheLastCompleteWriteOnCancellation()
    {
        var directory = Directory.CreateTempSubdirectory("plm-counts-");
        var keys = new EphemeralDataProtectionProvider();
        ProjectCountCheckpoint Create(string company) => new(directory.FullName, company, keys, null);
        try
        {
            var key = ProjectCountCheckpoint.Digest("版本1/图档/关系");
            var cache = Create("公司A");
            Assert.False(cache.TryGet(key, out _));
            await cache.SaveAsync(new() { [key] = new(7, 4, 3) }, default);
            var after = Create("公司A");
            Assert.True(after.TryGet(key, out var counts));
            Assert.Equal(new ProjectCountCheckpoint.Counts(7, 4, 3), counts);
            Assert.False(after.TryGet(ProjectCountCheckpoint.Digest("版本2/图档/关系"), out _));
            Assert.False(Create("公司B").TryGet(key, out _));
            var other = new ProjectCountCheckpoint(directory.FullName, "公司A", new EphemeralDataProtectionProvider(), null);
            Assert.False(other.TryGet(key, out _));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                cache.SaveAsync(new() { [key] = new(9, 6, 3) }, new CancellationToken(true)));
            Assert.True(Create("公司A").TryGet(key, out var unchanged));
            Assert.Equal(counts, unchanged);
            var file = Assert.Single(directory.GetFiles());
            var bytes = await File.ReadAllBytesAsync(file.FullName);
            bytes[^1] ^= 1;
            await File.WriteAllBytesAsync(file.FullName, bytes);
            Assert.False(Create("公司A").TryGet(key, out _));
            await cache.SaveAsync(new() { [key] = new(2, 4, 3) }, default);
            Assert.False(Create("公司A").TryGet(key, out _));
        }
        finally
        {
            foreach (var file in directory.GetFiles()) file.Delete();
            directory.Delete();
        }
    }
}
