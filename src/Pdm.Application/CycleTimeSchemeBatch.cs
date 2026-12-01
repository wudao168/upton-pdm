using System.Text.Json;
using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CycleTimeSchemeSelection(Guid Id, DateTimeOffset ExpectedSavedAt);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CycleTimeSchemeChanges(string? ProductName, JsonElement RequiredCycleTime, string? Notes);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EditCycleTimeSchemesRequest(IReadOnlyList<CycleTimeSchemeSelection?>? Items, CycleTimeSchemeChanges? Changes);

public sealed record CycleTimeSchemeBatch(IReadOnlyDictionary<Guid, DateTimeOffset> Revisions, CycleTimeSchemeChanges Changes)
{
    public const int MaximumRecords = 100;
    public const int MaximumPayloadBytes = 16 * 1024 * 1024;
}

public static partial class CycleTimeSchemes
{
    public static void RequireRevision(DateTimeOffset expected)
    {
        if (expected < MinimumSavedAt || expected.UtcTicks % 10 != 0 || expected.UtcTicks > DateTimeOffset.MaxValue.UtcTicks - 10)
            throw new PdmRuleException("节拍方案的保存版本无效，请刷新记录后重试。");
    }

    public static CycleTimeSchemeBatch PrepareBatch(EditCycleTimeSchemesRequest request)
    {
        if (request.Items is not { Count: > 0 and <= CycleTimeSchemeBatch.MaximumRecords })
            throw new PdmRuleException($"请勾选 1 至 {CycleTimeSchemeBatch.MaximumRecords} 条节拍方案。");

        var revisions = new Dictionary<Guid, DateTimeOffset>(request.Items.Count);
        foreach (var item in request.Items)
        {
            if (item is null || item.Id == Guid.Empty || !revisions.TryAdd(item.Id, item.ExpectedSavedAt))
                throw new PdmRuleException("批量编辑的节拍方案编号无效或重复。");
            RequireRevision(item.ExpectedSavedAt);
        }

        if (request.Changes is not { } changes || (changes.ProductName is null && changes.Notes is null
            && changes.RequiredCycleTime.ValueKind == JsonValueKind.Undefined))
            throw new PdmRuleException("请至少选择一个要修改的字段。");

        return new CycleTimeSchemeBatch(revisions, new CycleTimeSchemeChanges(
            changes.ProductName is null ? null : Text(changes.ProductName),
            changes.RequiredCycleTime.ValueKind == JsonValueKind.Undefined ? default : Numeric(changes.RequiredCycleTime, positive: true),
            changes.Notes is null ? null : Text(changes.Notes, 12000)));
    }

    public static CycleTimeSchemeRecord? ApplyBatchChange(CycleTimeSchemeRecord existing, CycleTimeSchemeChanges changes,
        DateTimeOffset expected, DateTimeOffset savedAt)
    {
        // Stored schemes already use the canonical save format. Preserve the operations and references as stored.
        var input = JsonSerializer.Deserialize<Scheme>(existing.SchemeJson, JsonOptions);
        if (input?.Project is not { } project)
            throw new PdmRuleException("原节拍方案格式无法读取，请打开方案核对。");

        var updated = project with
        {
            ProductName = changes.ProductName ?? project.ProductName,
            RequiredCycleTime = changes.RequiredCycleTime.ValueKind == JsonValueKind.Undefined ? project.RequiredCycleTime : changes.RequiredCycleTime,
            Notes = changes.Notes ?? project.Notes,
            Author = ""
        };
        if (updated.ProductName == project.ProductName && updated.Notes == project.Notes
            && JsonElement.DeepEquals(updated.RequiredCycleTime, project.RequiredCycleTime))
            return null;
        if (expected != existing.Summary.SavedAt)
            throw new PdmConflictException("所选节拍方案已有更新，请刷新记录后重试。");

        return BuildRecord(existing.Summary.Id, input with { Project = updated }, updated, existing.Summary.Author,
            existing.SavedBy, savedAt, expected);
    }
}
