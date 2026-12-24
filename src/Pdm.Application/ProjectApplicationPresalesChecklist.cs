using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProjectApplicationPresalesItemInput(string Key, string Name, string Status,
    string? Note = null, string? Responsible = null, DateOnly? DueDate = null, IReadOnlyList<Guid>? FileIds = null);

public sealed record ProjectApplicationPresalesItem(string Key, string Name, string Status,
    string? Note, string? Responsible, string? ResponsibleName, DateOnly? DueDate, IReadOnlyList<Guid> FileIds,
    string? ConfirmedBy = null, string? ConfirmedByName = null, DateTimeOffset? ConfirmedAt = null);

public sealed record SaveProjectApplicationPresalesChecklist(long ExpectedRowVersion,
    IReadOnlyList<ProjectApplicationPresalesItemInput> Items, IReadOnlyList<Guid> AddedFileIds);

public sealed record SupplementProjectApplicationPresalesItem(long ExpectedRowVersion, IReadOnlyList<Guid> FileIds, string? NewItemName = null);

public static class ProjectApplicationPresalesChecklist
{
    public const string Unconfirmed = "unconfirmed", Provided = "provided", Pending = "pending", NotApplicable = "notApplicable";
    public const int MaxItems = 40;
    private static readonly (string Key, string Name)[] Defaults =
    [
        ("technical-agreement", "技术协议"), ("brand-list", "品牌清单"), ("3d-drawings", "3D 图纸"), ("2d-drawings", "2D 图纸")
    ];

    public static ProjectApplicationPresalesItem[] NewItems() =>
        Defaults.Select(item => new ProjectApplicationPresalesItem(item.Key, item.Name, Unconfirmed, null, null, null, null, [])).ToArray();

    public static bool CanCollaborate(ProjectApplication application, string actor) =>
        application.PresalesItems is not null && (application.ApprovedPresalesAssignees ?? application.Data.Input.PresalesUsernames ?? [])
            .Contains(actor, StringComparer.OrdinalIgnoreCase);

    public static bool CanConfirm(ProjectApplication application) =>
        application.Status is ProjectApplicationService.Draft or ProjectApplicationService.Returned or ProjectApplicationService.Withdrawn;

    public static void ValidateFileIds(IReadOnlyList<Guid> ids)
    {
        if (ids.Count > ProjectApplicationPresales.MaxFiles || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Count)
            throw new PdmRuleException($"请核对售前资料文件，同一批最多选择 {ProjectApplicationPresales.MaxFiles} 个不同文件。");
    }

    public static ProjectApplicationPresalesItem[] Verify(
        IReadOnlyList<ProjectApplicationPresalesItemInput>? supplied, IReadOnlyList<ProjectApplicationPresalesItem>? previous,
        IReadOnlyList<Guid> availableFiles, IReadOnlyDictionary<string, string> people,
        string actor, string actorName, DateTimeOffset at, bool submit)
    {
        var defaults = Defaults.ToDictionary(item => item.Key, item => item.Name);
        var old = (previous ?? NewItems()).ToDictionary(item => item.Key);
        var rows = supplied ?? old.Values.Select(ToInput).ToArray();
        if (rows.Count > MaxItems) throw new PdmRuleException($"售前资料清单最多可维护 {MaxItems} 项。");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowedFiles = availableFiles.ToHashSet();
        var result = new List<ProjectApplicationPresalesItem>(rows.Count);
        foreach (var row in rows)
        {
            if (row is null || string.IsNullOrEmpty(row.Key) || !keys.Add(row.Key) ||
                (!defaults.ContainsKey(row.Key) && !Guid.TryParseExact(row.Key, "D", out _)))
                throw new PdmRuleException("售前资料清单存在无效或重复的项目。");
            var name = defaults.GetValueOrDefault(row.Key) ?? row.Name?.Trim() ?? "";
            if (name.Length is 0 or > 100 || !names.Add(name)) throw new PdmRuleException("售前资料名称不能为空、重复或超过 100 字。");
            var status = row.Status;
            var note = status is Pending or NotApplicable ? row.Note?.Trim() : null;
            var responsible = status is Pending ? row.Responsible?.Trim() : null;
            var due = status is Pending ? row.DueDate : null;
            var files = (row.FileIds ?? []).Distinct().ToArray();
            if (files.Length > ProjectApplicationPresales.MaxFiles || files.Any(id => !allowedFiles.Contains(id)))
                throw new PdmRuleException($"「{name}」包含尚未上传完成或不属于本申请的文件。");
            if (note?.Length > 500) throw new PdmRuleException($"「{name}」的原因最多填写 500 字。");
            if (status is not (Unconfirmed or Provided or Pending or NotApplicable))
                throw new PdmRuleException($"请选择「{name}」的确认状态。");
            if (status == Provided && files.Length == 0) throw new PdmRuleException($"请为「{name}」关联已上传的文件。");
            if (status == Pending && (string.IsNullOrWhiteSpace(note) || responsible is null || !people.ContainsKey(responsible) || due is null || due == DateOnly.MinValue))
                throw new PdmRuleException($"请填写「{name}」的待补原因、补件人和预计日期。");
            if (status == NotApplicable && string.IsNullOrWhiteSpace(note)) throw new PdmRuleException($"请填写「{name}」不适用的原因。");
            if (submit && status == Unconfirmed) throw new PdmRuleException($"请确认「{name}」是否提供，再提交立项申请。");

            var before = old.GetValueOrDefault(row.Key);
            var unchanged = before is not null && before.Name == name && before.Status == status && before.Note == note &&
                string.Equals(before.Responsible, responsible, StringComparison.OrdinalIgnoreCase) && before.DueDate == due &&
                before.FileIds.ToHashSet().SetEquals(files);
            result.Add(new(row.Key, name, status, note, responsible, responsible is null ? null : people.GetValueOrDefault(responsible),
                due, files, status == Unconfirmed ? null : unchanged ? before!.ConfirmedBy : actor,
                status == Unconfirmed ? null : unchanged ? before!.ConfirmedByName : actorName,
                status == Unconfirmed ? null : unchanged ? before!.ConfirmedAt : at));
        }
        if (Defaults.Any(item => !keys.Contains(item.Key))) throw new PdmRuleException("技术协议、品牌清单、3D 图纸和 2D 图纸需逐项确认。");
        return result.ToArray();
    }

    public static ProjectApplicationPresalesItemInput ToInput(ProjectApplicationPresalesItem row) =>
        new(row.Key, row.Name, row.Status, row.Note, row.Responsible, row.DueDate, row.FileIds);
}
