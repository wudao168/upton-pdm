using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Upton.Pdm.Domain;

public sealed record BomReleaseConfirmation(string Token, string Actor, DateTimeOffset ConfirmedAt, string Reason);

public static class BomReleaseReview
{
    private static KeyValuePair<Guid, Guid>[] Sorted(IReadOnlyDictionary<Guid, Guid> versions) => versions.Count switch
    {
        0 => [],
        1 => versions.ToArray(),
        _ => versions.OrderBy(pair => pair.Key).ToArray()
    };

    public static string Token(BomItem item, IReadOnlyDictionary<Guid, Guid> versions) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new BomReviewFields(item, Sorted(versions)), BomReviewJson.Default.BomReviewFields)));

    // The version sets have been resolved before this batch starts. Do not share the batch
    // across reads or retain references to a mutable repository version map.
    public sealed class Batch : IDisposable
    {
        private readonly Dictionary<Guid, KeyValuePair<Guid, Guid>[]> sourceVersions;
        private readonly System.Buffers.ArrayBufferWriter<byte> bytes = new();
        private readonly Utf8JsonWriter writer;
        private static readonly System.Text.Json.Serialization.Metadata.JsonTypeInfo<BomReviewFields> Fields =
            BomReviewJson.Default.BomReviewFields;
        private static readonly Action<Utf8JsonWriter, BomReviewFields>? WriteFields = Fields.SerializeHandler;

        public Batch(IReadOnlyDictionary<Guid, Dictionary<Guid, Guid>> modelVersions)
        {
            sourceVersions = modelVersions.ToDictionary(pair => pair.Key, pair => Sorted(pair.Value));
            // 内部审核摘要只由固定的字段生成器写入，用户文本仍经 JSON 编码。
            writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { SkipValidation = true });
        }

        public string Token(BomItem item)
        {
            bytes.ResetWrittenCount();
            writer.Reset(bytes);
            var fields = new BomReviewFields(item, item.SourceDocumentId is Guid id ? sourceVersions[id] : []);
            if (WriteFields is { } write) write(writer, fields);
            else JsonSerializer.Serialize(writer, fields, Fields);
            writer.Flush();
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(bytes.WrittenSpan, hash);
            return Convert.ToHexString(hash);
        }

        public void Dispose() => writer.Dispose();
    }
}

internal readonly struct BomReviewFields(BomItem row, KeyValuePair<Guid, Guid>[] versions)
{
    public Guid Id => row.Id;
    public BomKind Kind => row.Kind;
    public string DrawingNumber => row.DrawingNumber;
    public string Name => row.Name;
    public decimal Quantity => row.Quantity;
    public string Unit => row.Unit;
    public string? Material => row.Material;
    public string? Specification => row.Specification;
    public string Revision => row.Revision;
    public string? Remark => row.Remark;
    public string? Brand => row.Brand;
    public string? SurfaceTreatment => row.SurfaceTreatment;
    public string? HeatTreatment => row.HeatTreatment;
    public string? Weight => row.Weight;
    public bool IsWearPart => row.IsWearPart;
    public string? ImpactStage => row.ImpactStage;
    public Guid? SourceDocumentId => row.SourceDocumentId;
    public string? SourceConfiguration => row.SourceConfiguration;
    public string? SourceInstancePath => row.SourceInstancePath;
    public string? ParentDrawingNumber => row.ParentDrawingNumber;
    public KeyValuePair<Guid, Guid>[] Versions => versions;
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(BomReviewFields))]
internal partial class BomReviewJson : JsonSerializerContext;
