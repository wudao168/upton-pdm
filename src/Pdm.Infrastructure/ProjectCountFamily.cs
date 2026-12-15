using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

// 每次查询独立持有行和索引。跨请求仅保留两个 SHA256，不保留文件名、配套数据或授权。
internal sealed class ProjectCountFamily
{
    internal sealed class DocumentRow
    {
        public Guid FamilyId { get; init; }
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public string FileName { get; init; } = "";
        public string Kind { get; init; } = "";
    }

    internal sealed class RelationRow
    {
        public Guid FamilyId { get; init; }
        public Guid ModelDocumentId { get; init; }
        public Guid DrawingDocumentId { get; init; }
    }

    internal readonly List<DocumentRow> Documents = [];
    internal readonly List<RelationRow> Relations = [];
    private readonly Lazy<ProjectReferenceDocumentCounts.Family> index;
    private readonly Lazy<ProjectReferenceDocumentCounts.Document[]> documents;
    private readonly Lazy<DocumentModelDrawingRelation[]> relations;

    internal ProjectCountFamily()
    {
        documents = new(() => Documents.Select(d => new ProjectReferenceDocumentCounts.Document(
            d.Id, d.ProjectId, d.FileName, Enum.Parse<DocumentKind>(d.Kind))).OrderBy(d => d.Id).ToArray());
        relations = new(() => Relations.Select(r => new DocumentModelDrawingRelation(r.ModelDocumentId, r.DrawingDocumentId))
            .OrderBy(r => r.ModelDocumentId).ThenBy(r => r.DrawingDocumentId).ToArray());
        index = new(() => new(documents.Value, relations.Value));
    }

    internal ProjectReferenceDocumentCounts.Family Index => index.Value;

    // 保持历史计数键的字节表示。查询顺序变化时重算，仍可命中原计数。
    internal string CanonicalDigest() => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { Documents = documents.Value, Relations = relations.Value })));

    // 行顺序只影响能否跳过排序。分区、行数、固定宽度标识和带长度的原始字符串共同界定输入。
    internal string InputDigest(string scope, Guid familyId, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int blockSize = 32 * 1024;
        var buffer = new ArrayBufferWriter<byte>();
        WriteText(scope);
        WriteGuid(familyId);
        WriteInt(Documents.Count);
        foreach (var row in Documents)
        {
            WriteGuid(row.Id);
            WriteGuid(row.ProjectId);
            WriteText(row.FileName);
            WriteText(row.Kind);
            if (buffer.WrittenCount >= blockSize) Flush();
        }
        WriteInt(Relations.Count);
        foreach (var row in Relations)
        {
            WriteGuid(row.ModelDocumentId);
            WriteGuid(row.DrawingDocumentId);
            if (buffer.WrittenCount >= blockSize) Flush();
        }
        Flush();
        return Convert.ToHexString(hash.GetHashAndReset());

        void WriteGuid(Guid id)
        {
            id.TryWriteBytes(buffer.GetSpan(16));
            buffer.Advance(16);
        }
        void WriteInt(int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(sizeof(int)), value);
            buffer.Advance(sizeof(int));
        }
        void WriteText(string value)
        {
            WriteInt(value.Length);
            buffer.Write(MemoryMarshal.AsBytes(value.AsSpan()));
        }
        void Flush()
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer.WrittenSpan);
            buffer.ResetWrittenCount();
        }
    }
}

internal sealed class ProjectCountFingerprintCache : IDisposable
{
    private readonly MemoryCache memory = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private readonly ConcurrentDictionary<string, Lock> rebuilding = new();

    internal ProjectCountCheckpoint.Fingerprint Resolve(ProjectCountFamily family, string scope, Guid familyId,
        ProjectCountCheckpoint? saved, CancellationToken ct, out bool reused)
    {
        ct.ThrowIfCancellationRequested();
        var input = family.InputDigest(scope, familyId, ct);
        reused = true;
        if (memory.TryGetValue(input, out ProjectCountCheckpoint.Fingerprint? hit) && hit is not null) return hit;
        var value = saved?.FindFingerprint(input);
        if (value is not null) return Remember(value);

        // 旧文件首次导入或同一变更被并发读取时，只串行核验同一份输入。锁内没有数据库或文件访问。
        ct.ThrowIfCancellationRequested();
        var gate = rebuilding.GetOrAdd(input, static _ => new Lock());
        lock (gate)
        {
            try
            {
                if (!memory.TryGetValue(input, out hit) || hit is null)
                {
                    reused = false;
                    hit = Remember(new(input, family.CanonicalDigest()));
                }
                ct.ThrowIfCancellationRequested();
                return hit;
            }
            finally
            {
                rebuilding.TryRemove(new KeyValuePair<string, Lock>(input, gate));
            }
        }
    }

    private ProjectCountCheckpoint.Fingerprint Remember(ProjectCountCheckpoint.Fingerprint value) =>
        memory.Set(value.Input, value, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30) });

    public void Dispose() => memory.Dispose();
}
