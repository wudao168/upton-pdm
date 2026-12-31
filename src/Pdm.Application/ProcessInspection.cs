using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record InspectionCriterion(string Name, string Type, decimal? Min, decimal? Max, string? Unit, bool AttachmentRequired);
public sealed record InspectionTemplate(Guid? Id, string Name, string? Station, string Kind, int Version, InspectionCriterion[] Items);
public sealed record InspectionUpload(string Name, byte[] Data);
public sealed record InspectionFile(Guid Id, string Name);
public sealed record InspectionReading(decimal[]? Numbers, bool? Passed, InspectionUpload[]? Files);
public sealed record InspectionValue(decimal[] Numbers, bool? Passed, InspectionFile[] Files, bool Qualified);
public sealed record SubmitInspection(Guid RequestId, string Kind, Guid? TemplateId, int TemplateVersion, Guid? OriginalId,
    string? Station, InspectionReading[]? Values, InspectionUpload[]? Files, string? Remark, Guid? ReleasePackageId,
    Guid? LotId, Guid? WorkstationId, decimal Quantity, decimal FailedQuantity, string? Disposition)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceKind { get; init; }
}
public sealed record InspectionResult(Guid Id, Guid ProjectId, string Kind, InspectionTemplate? Template, string Station,
    InspectionValue[] Values, InspectionFile[] Files, string Remark, Guid? ReleasePackageId, Guid? LotId,
    Guid? WorkstationId, decimal Quantity, decimal FailedQuantity, string Disposition, string ActorName,
    DateTimeOffset CreatedAt, Guid? OriginalId, Guid? IssueId, string DrawingNumber = "", string PartName = "", string Route = "")
{
    public bool Qualified => FailedQuantity == 0;
    public bool IssuePending => !Qualified && IssueId is null;
    public string Revision { get; init; } = "";
    public string PackageNumber { get; init; } = "";
    public IEnumerable<InspectionFile> Attachments() => Files.Concat(Values.SelectMany(x => x.Files));
}
public sealed record InspectionEntry(InspectionResult Result, string Actor, string Hash);
public sealed record InspectionCatalog(long Version, InspectionTemplate[] Templates);
public sealed record InspectionPending(Guid ProjectId, string ProjectCode, string DrawingNumber, string PartName,
    string Route, Guid ReleasePackageId, Guid LotId, Guid WorkstationId, string WorkstationName, decimal RemainingQuantity,
    string Unit, string Revision, string PackageNumber, string? SourceKind = null);
public sealed record InspectionPage(bool CanManage, bool CanAssemble, bool CanIncoming, bool CanReportIssue,
    InspectionTemplate[] Templates, InspectionResult[] Records);
public sealed record InspectionProject(Guid Id, string Code, string Name);

public interface IProcessInspectionStore
{
    Task<InspectionCatalog> CatalogAsync(Guid project, CancellationToken ct);
    Task<InspectionEntry?> EntryAsync(Guid project, Guid id, CancellationToken ct);
    Task<InspectionResult[]> HistoryAsync(Guid project, CancellationToken ct);
    Task<bool> CommitInspectionAsync(Guid project, InspectionCatalog expected, InspectionTemplate[]? templates,
        InspectionEntry? entry, Dictionary<Guid, byte[]> files, ProductionTrackingRecord? production, CancellationToken ct);
    Task LinkIssueAsync(Guid project, Guid id, Guid issueId, CancellationToken ct);
    Task<byte[]?> FileAsync(Guid project, Guid id, CancellationToken ct);
}

public static class InspectionValidation
{
    public static InspectionTemplate Normalize(InspectionTemplate template)
    {
        if (template.Kind is not ("assembly" or "incoming") || string.IsNullOrWhiteSpace(template.Name)
            || template.Name.Length > 100 || template.Station?.Length > 100
            || template.Kind == "assembly" && string.IsNullOrWhiteSpace(template.Station))
            throw new PdmRuleException("请填写模板名称及装配工站，长度均不超过 100 字。");
        if (template.Items is not { Length: > 0 and <= 100 }) throw new PdmRuleException("每份模板须设置 1 至 100 个检查项目。");
        var items = new List<InspectionCriterion>();
        foreach (var item in template.Items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 100 || item.Unit?.Length > 20)
                throw new PdmRuleException("请填写检查项名称（最多 100 字），单位最多 20 字。");
            if (item.Type switch
            {
                "check" => false,
                "range" => item.Min is null || item.Max is null || item.Min > item.Max,
                "spread" => item.Max is null or < 0,
                "max" => item.Max is null,
                _ => true
            }) throw new PdmRuleException($"请核对「{item.Name}」的检查方式和判定范围。");
            items.Add(item with { Name = item.Name.Trim(), Unit = item.Type == "check" ? "" : item.Unit?.Trim() ?? "",
                Min = item.Type == "range" ? item.Min : null, Max = item.Type == "check" ? null : item.Max });
        }
        return template with { Id = template.Id ?? Guid.NewGuid(), Version = template.Version + 1,
            Station = template.Station?.Trim() ?? "", Name = template.Name.Trim(), Items = items.ToArray() };
    }

    public static InspectionResult Evaluate(Guid project, SubmitInspection input, InspectionTemplate? template, InspectionResult? original,
        string actorName, DateTimeOffset now, Dictionary<Guid, byte[]> blobs)
    {
        bool assembly = input.Kind == "assembly";
        if (input.RequestId == Guid.Empty || !assembly && input.Kind != "incoming"
            || input.Station?.Length > 100 || input.Remark?.Length > 1000)
            throw new PdmRuleException("请检查检验类型和操作编号，工站最多 100 字，备注最多 1000 字。");
        if (assembly && (template is null || input.LotId.HasValue || input.ReleasePackageId.HasValue || input.WorkstationId.HasValue)
            || !assembly && (input.LotId is null || input.WorkstationId is null || input.ReleasePackageId is null))
            throw new PdmRuleException("装配自检需选择工站模板，来料检验需选择生产批次和工位。");
        if (template?.Id != input.TemplateId || template is not null && (template.Kind != input.Kind || input.TemplateVersion != template.Version))
            throw new PdmConflictException("检验模板已变更，请刷新并核对标准后重新提交。");
        if (original is not null && (original.Qualified || original.Disposition != "rework" || original.Kind != input.Kind
            || original.LotId != input.LotId || original.ReleasePackageId != input.ReleasePackageId
            || original.Template?.Id != input.TemplateId || original.ProjectId != project))
            throw new PdmRuleException("复检只能关联本项目同一批次或工站的返工记录。");
        var readings = input.Values ?? [];
        if (readings.Length != (template?.Items.Length ?? 0)) throw new PdmRuleException("请逐项填写检查结果，不得遗漏。");
        var total = 0;
        InspectionFile[] Upload(InspectionUpload[]? uploads)
        {
            var result = new List<InspectionFile>();
            foreach (var file in uploads ?? [])
            {
                if (file is null || string.IsNullOrWhiteSpace(file.Name) || file.Name.Length > 200 || file.Name.Any(char.IsControl)
                    || file.Name.IndexOfAny(['/', '\\', ':']) >= 0) throw new PdmRuleException("请检查附件文件名，名称最长 200 字。");
                QualityInspectionService.ValidateFileName(file.Name);
                if (file.Data is not { Length: > 0 and <= 5242880 } || (total += file.Data.Length) > 10485760 || blobs.Count >= 10)
                    throw new PdmRuleException("附件不能为空，单件最多 5 MB，每次最多 10 件且合计不超过 10 MB。");
                var id = Guid.NewGuid();
                blobs.Add(id, file.Data);
                result.Add(new(id, file.Name));
            }
            return result.ToArray();
        }
        var values = new List<InspectionValue>();
        for (var i = 0; i < readings.Length; i++)
        {
            var item = template!.Items[i];
            var reading = readings[i] ?? throw new PdmRuleException($"请填写「{item.Name}」。");
            var numbers = reading.Numbers ?? [];
            if (numbers.Length > 200 || numbers.Any(x => x is > 1000000000000m or < -1000000000000m))
                throw new PdmRuleException($"请核对「{item.Name}」的实测值，最多录入 200 个数值。");
            if (original?.Values[i] is { Qualified: true } prior)
            {
                if (!numbers.SequenceEqual(prior.Numbers) || reading.Passed != prior.Passed || reading.Files?.Length > 0)
                    throw new PdmRuleException("复检只需重新填写不合格项，已合格数据不可变更。");
                values.Add(prior);
                continue;
            }
            var files = Upload(reading.Files);
            if (item.AttachmentRequired && files.Length == 0) throw new PdmRuleException($"请补充「{item.Name}」的必填附件。");
            bool pass = item.Type switch
            {
                "max" when numbers.Length == 1 => numbers[0] <= item.Max,
                "range" when numbers.Length == 1 => numbers[0] >= item.Min && numbers[0] <= item.Max,
                "spread" when numbers.Length >= 2 => numbers.Max() - numbers.Min() <= item.Max,
                "check" when numbers.Length == 0 && reading.Passed.HasValue => reading.Passed.Value,
                _ => throw new PdmRuleException($"请补齐「{item.Name}」的检查结果，极差至少需两个实测值。")
            };
            values.Add(new(numbers, item.Type == "check" ? reading.Passed : null, files, pass));
        }
        var quantity = assembly ? 1 : input.Quantity;
        var failed = assembly ? (values.All(v => v.Qualified) ? 0 : 1) : input.FailedQuantity;
        if (quantity <= 0 || failed < 0 || failed > quantity || failed == 0 && values.Any(x => !x.Qualified))
            throw new PdmRuleException("请核对检验总量和不合格数量，超差时须登记不合格数量。");
        if (failed > 0 && (input.Disposition is not ("rework" or "scrap") || string.IsNullOrWhiteSpace(input.Remark)))
            throw new PdmRuleException("请填写异常原因并选择返工或报废。");
        return new(input.RequestId, project, input.Kind, template, template?.Station ?? "", values.ToArray(), Upload(input.Files),
            input.Remark?.Trim() ?? "", input.ReleasePackageId, input.LotId, input.WorkstationId, quantity, failed,
            failed == 0 ? "" : input.Disposition!, actorName, now, original?.Id, original?.IssueId);
    }
}
