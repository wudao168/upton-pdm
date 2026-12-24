using System.Globalization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record OplImportWorkbook(string MainProject, string Subproject, IReadOnlyList<OplImportRow> Rows);
public sealed record OplImportRow(int Line, string Number, string Project, string Priority, string Status, string Description,
    string Solution, string Owner, DateOnly? DueDate, DateOnly? ExpectedCompletionDate, string? Error);
public sealed record OplImportPreviewRow(int Line, string State, string Project, string Description, string Owner, string Message);
public sealed record OplImportWrite(OplIssue Issue, UserNotification? Assignment);

public sealed partial class ProjectOplService
{
    public const int MaxImportRows = 200;
    public sealed record PreparedOplRow(int Line, Guid Id, Guid? RelatedProjectId, OplInput Input, bool NotifyOwner);
    public sealed record OplImportBatch(Guid RootId, IReadOnlyList<PreparedOplRow> NewRows, IReadOnlyList<OplImportPreviewRow> Preview)
    {
        public bool CanCommit => NewRows.Count > 0 && Preview.All(row => row.State != "error");
    }

    public async Task<OplImportBatch> PreviewImportAsync(Guid projectId, OplImportWorkbook workbook, string actor, UserRole role, CancellationToken ct)
    {
        var root = await AccessAsync(projectId, actor, role, ct);
        await RequireOperationAsync(projectId, actor, "project.opl.create", ct);
        var family = (await projects.ListProjectFamilyHeadersAsync(root.Id, ct)).ToDictionary(project => project.Code, StringComparer.OrdinalIgnoreCase);
        var current = projectId == root.Id ? root : family.Values.FirstOrDefault(project => project.Id == projectId)
            ?? throw new PdmConflictException("当前子项目已变更，请刷新后重新导入。");
        if (workGate is not null) await workGate.RequireRunningAsync(projectId, ct);
        if (workbook.MainProject is not ("" or "—") && !Same(workbook.MainProject, root.Code)
            || workbook.Subproject is not ("" or "—") && !Same(workbook.Subproject, current.Code))
            throw new PdmRuleException("Excel 中的项目号与当前项目不一致，请打开对应项目后导入。");
        var existing = workbook.Rows.Any(row => row.Number.Length > 0)
            ? (await issues.ListAsync(root.Id, ct)).ToDictionary(issue => issue.Number) : [];
        var owners = workbook.Rows.Any(row => row.Number.Length == 0 && row.Owner is not ("" or "—" or "待分派"))
            ? (await projects.ListUsersAsync(ct)).Where(user => user.IsActive && !string.IsNullOrWhiteSpace(user.DisplayName)
                && !Same(user.DisplayName, user.Username)).ToLookup(user => user.DisplayName.Trim(), StringComparer.OrdinalIgnoreCase)
            : Array.Empty<UserAccount>().ToLookup(user => user.DisplayName, StringComparer.OrdinalIgnoreCase);
        var readable = new Dictionary<Guid, bool> { [projectId] = true };
        var readyTargets = new Dictionary<Guid, string?> { [projectId] = null };
        var eligible = new Dictionary<(Guid, string), bool>();
        var newRows = new List<PreparedOplRow>();
        var preview = new List<OplImportPreviewRow>();
        if (workbook.Rows.Count(row => row.Number.Length == 0) > MaxImportRows)
            throw new PdmRuleException($"单次最多新增 {MaxImportRows} 条 OPL，请拆分后再导入。");

        foreach (var row in workbook.Rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (row.Number.Length > 0)
                {
                    if (!int.TryParse(row.Number, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                        || !existing.TryGetValue(number, out var issue))
                        throw new PdmRuleException("序号不在当前范围内。新增问题请将序号留空。");
                    var target = issue.RelatedProjectId ?? root.Id;
                    if (!readable.TryGetValue(target, out var mayRead))
                        readable[target] = mayRead = await CanViewAsync(target, actor, ct);
                    if (!mayRead || projectId != root.Id && target != projectId)
                        throw new PdmRuleException("序号不在当前范围内。新增问题请将序号留空。");
                    preview.Add(new(row.Line, "skip", row.Project, row.Description, row.Owner, $"已有序号 {number}，已跳过。"));
                    continue;
                }

                if (row.Error is not null) throw new PdmRuleException(row.Error);
                if (row.Status is not ("" or "待处理"))
                    throw new PdmRuleException("新增问题的实施状态请留空或填写「待处理」。");
                var priority = row.Priority.Length == 0 ? "普通" : row.Priority;
                ValidateDetails(row.Description, priority, "待处理", row.Solution);
                var targetProject = row.Project switch
                {
                    "" or "—" => current,
                    "项目整体" => root,
                    _ => family.GetValueOrDefault(row.Project)
                };
                if (targetProject is null || projectId != root.Id && targetProject.Id != projectId)
                    throw new PdmRuleException("请填写当前范围内的子项目号。");
                if (!readyTargets.TryGetValue(targetProject.Id, out var targetError))
                {
                    try
                    {
                        await RequireOperationAsync(targetProject.Id, actor, "project.opl.create", ct);
                        if (workGate is not null) await workGate.RequireRunningAsync(targetProject.Id, ct);
                    }
                    catch (UnauthorizedAccessException) { targetError = "无权在该子项目新增 OPL。"; }
                    catch (PdmConflictException exception) { targetError = exception.Message; }
                    readyTargets[targetProject.Id] = targetError;
                }
                if (targetError is not null) throw new PdmRuleException(targetError);
                var owner = "";
                if (row.Owner is not ("" or "—" or "待分派"))
                {
                    var matches = new List<string>();
                    foreach (var candidate in owners[row.Owner])
                    {
                        var key = (targetProject.Id, candidate.Username);
                        if (!eligible.TryGetValue(key, out var allowed))
                            eligible[key] = allowed = await CanReceiveAssignmentAsync(targetProject.Id, candidate.Username, ct);
                        if (allowed) matches.Add(candidate.Username);
                    }
                    if (matches.Count != 1) throw new PdmRuleException(matches.Count == 0
                        ? "负责人姓名未匹配到有权处理该项目 OPL 的在职人员。"
                        : "存在多位可选的同名负责人。请留空，导入后在问题详情中选择。");
                    owner = matches[0];
                }
                Guid? related = targetProject.Id == root.Id ? null : targetProject.Id;
                var input = new OplInput(row.Description, priority, "待处理", owner, row.DueDate, row.Solution, 0, [], related)
                {
                    ExpectedCompletionDate = row.ExpectedCompletionDate
                };
                newRows.Add(new(row.Line, Guid.NewGuid(), related, input, owner.Length > 0));
                preview.Add(new(row.Line, "add", targetProject.Code, row.Description, row.Owner, ""));
            }
            catch (PdmRuleException error)
            {
                preview.Add(new(row.Line, "error", row.Project, row.Description, row.Owner, error.Message));
            }
        }
        return new(root.Id, newRows, preview);
    }

    public async Task<int> CommitImportAsync(Guid projectId, OplImportWorkbook workbook, OplImportBatch preview, Guid batchId,
        string actor, UserRole role, CancellationToken ct)
    {
        if (!preview.CanCommit) throw new PdmRuleException("请先修正预览中的问题，并确认至少有一条新增记录。");
        var current = await PreviewImportAsync(projectId, workbook, actor, role, ct);
        if (!current.CanCommit || preview.RootId != current.RootId || preview.NewRows.Count != current.NewRows.Count
            || !preview.NewRows.Zip(current.NewRows).All(pair => pair.First.Line == pair.Second.Line
                && pair.First.RelatedProjectId == pair.Second.RelatedProjectId && Same(pair.First.Input.Owner, pair.Second.Input.Owner)))
            throw new PdmConflictException("项目、人员或可导入内容已变化，请重新预览后确认。");

        var now = clock.GetUtcNow();
        var writes = current.NewRows.Zip(preview.NewRows, (row, earlier) =>
        {
            var input = row.Input;
            var issue = new OplIssue(earlier.Id, current.RootId, 0, input.Description.Trim(), input.Priority, input.Status, input.Owner,
                input.DueDate, input.Solution.Trim(), actor, now, null, actor, now, 0, [], "Excel", RelatedProjectId: row.RelatedProjectId,
                ExpectedCompletionDate: input.ExpectedCompletionDate);
            return new OplImportWrite(issue, row.NotifyOwner ? CreateAssignment(issue, row.RelatedProjectId ?? current.RootId) : null);
        }).ToArray();
        await issues.ImportAsync(current.RootId, writes,
            new(batchId, now, actor, "project.opl.import", nameof(Project), projectId.ToString(), $"批量导入 {writes.Length} 条开口问题") { ProjectScopeId = projectId }, ct);
        return writes.Length;
    }
}
