using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public static class ProjectReferenceDocumentCounts
{
    public sealed record Document(Guid Id, Guid ProjectId, string FileName, DocumentKind Kind);

    public static (int All, int Model, int Drawing) Count(DocumentReferenceNode? root, Guid projectId,
        IReadOnlyList<Document> documents, IReadOnlyList<DocumentModelDrawingRelation> relations)
        => new Family(documents, relations).Count(root, projectId,
            static n => new(n.DocumentId, n.FileName, n.Kind, n.InstancePath, n.Children));

    // 统计只需要引用身份、文件名、类型和实例路径。不会使用该投影打开图档或生成 BOM。
    private sealed class SnapshotNode
    {
        public Guid? DocumentId { get; init; }
        public string FileName { get; init; } = "";
        public DocumentKind Kind { get; init; }
        public string InstancePath { get; init; } = "";
        public required SnapshotNode[] Children { get; init; }
    }

    internal readonly record struct Node<T>(Guid? DocumentId, string FileName, DocumentKind Kind,
        string InstancePath, IReadOnlyList<T> Children);

    // 同一轮请求中同一项目家族复用索引，不在请求之间保留文件名和配套关系。
    internal sealed class Family
    {
        private readonly Dictionary<string, Guid> byFile;
        private readonly ILookup<Guid, Guid> drawingsByModel;
        private readonly ILookup<Guid, Document> byProject;

        internal Family(IReadOnlyList<Document> documents, IReadOnlyList<DocumentModelDrawingRelation> relations)
        {
            var byId = documents.ToDictionary(d => d.Id);
            byFile = documents.GroupBy(d => FileKey(d.FileName))
                .Where(g => g.Key.Length > 0 && g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single().Id);
            drawingsByModel = relations.Where(r => byId.TryGetValue(r.DrawingDocumentId, out var drawing)
                    && drawing.Kind == DocumentKind.Drawing)
                .ToLookup(r => r.ModelDocumentId, r => r.DrawingDocumentId);
            byProject = documents.ToLookup(d => d.ProjectId);
        }

        private static string FileKey(string name)
        {
            var trimmed = name.Trim();
            return trimmed[(Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\')) + 1)..].ToLowerInvariant();
        }

        internal (int All, int Model, int Drawing) CountSnapshot(ReadOnlySpan<byte> utf8, Guid projectId)
        {
            var root = JsonSerializer.Deserialize<SnapshotNode>(utf8, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("引用快照内容为空，无法统计图档。");
            return Count(root, projectId, static n => new(n.DocumentId, n.FileName, n.Kind, n.InstancePath, n.Children));
        }

        internal (int All, int Model, int Drawing) Count<T>(T? root, Guid projectId, Func<T, Node<T>> read) where T : class
        {
            var kinds = new Dictionary<string, DocumentKind>(StringComparer.OrdinalIgnoreCase);
            void Visit(Node<T> node)
            {
                var documentId = node.DocumentId;
                if (documentId is null && byFile.TryGetValue(FileKey(node.FileName), out var resolvedId)) documentId = resolvedId;
                var key = documentId?.ToString() ?? node.FileName.Trim().ToLowerInvariant();
                if (key.Length > 0) kinds.TryAdd(key, node.Kind);
                HashSet<string>? paths = null;
                foreach (var child in node.Children)
                {
                    var item = read(child);
                    if (string.IsNullOrWhiteSpace(item.InstancePath) ||
                        (paths ??= new(StringComparer.OrdinalIgnoreCase)).Add(item.InstancePath.Trim())) Visit(item);
                }
                if (documentId is Guid modelId && node.Kind != DocumentKind.Drawing)
                    foreach (var drawingId in drawingsByModel[modelId]) kinds.TryAdd(drawingId.ToString(), DocumentKind.Drawing);
            }
            if (root is not null) Visit(read(root));
            foreach (var document in byProject[projectId]) kinds.TryAdd(document.Id.ToString(), document.Kind);
            var drawingCount = kinds.Values.Count(kind => kind == DocumentKind.Drawing);
            return (kinds.Count, kinds.Count - drawingCount, drawingCount);
        }
    }
}
