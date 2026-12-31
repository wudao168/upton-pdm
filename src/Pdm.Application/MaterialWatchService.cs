using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Domain;
using static Upton.Pdm.Application.UnreleasedMaterials;

namespace Upton.Pdm.Application;

public sealed record MaterialPendingLine(string Key, string Kind, string Code, string Name, Guid[] ItemIds, decimal Remaining,
    string Reason, DateOnly Since, int Days, int Level, string Status, string[] Engineers, string[] EngineerIds, DateOnly? Deadline,
    DateOnly? DeferredUntil, string? DelayReason, bool CanDefer, Guid? PackageId, bool Historical,
    decimal TargetQuantity, decimal PublishedQuantity, decimal InReviewQuantity, bool Locked)
{
    public decimal Quantity => Remaining;
}
public sealed record ProjectMaterials(Guid ProjectId, string ProjectCode, string Department, long Version, MaterialPendingLine[] Rows)
{
    public MaterialQuantityTotals[] Totals { get; init; } = [];
}
public sealed record MaterialWatchActivation(DateTimeOffset At);

public sealed partial class PdmWorkflowService
{
    internal Task<IReadOnlyList<BomItem>> ReadReleaseRowsAsync(Guid id, BomKind kind, CancellationToken ct) =>
        ReadCurrentBomAsync(id, kind, ct);

}

// Keep only routing hints in memory. The inbox always rereads the matching project, grants and persisted rows.
public sealed class MaterialWatchIndex
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (Guid? Company, string[] People)> projects = new();
    public void Update(Project project, string[] people)
    {
        if (people.Length == 0) projects.TryRemove(project.Id, out _);
        else projects[project.Id] = (project.OrganizationId, people);
    }
    public Guid[] For(CurrentTenant user) => projects.Where(pair => pair.Value.Company == user.CompanyId
        && pair.Value.People.Contains(user.Username, StringComparer.OrdinalIgnoreCase)).Select(pair => pair.Key).ToArray();
}

public sealed class MaterialWatchService(IPdmRepository repo, IProjectPlanningRepository plans, ProjectWorkGate gate,
    IWorkHoursCalendar calendar, PdmWorkflowService workflow, TimeProvider clock, MaterialWatchIndex index)
{
    private IMaterialWatchStore Store => (IMaterialWatchStore)repo;
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static T Parse<T>(MaterialWatchDocument doc) => JsonSerializer.Deserialize<T>(doc.Body, Json)!;
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static string Permission(BomKind kind, string operation) =>
        $"bom.{(kind == BomKind.Electrical ? "electrical" : "mechanical")}.row.{operation}";
    public static bool CanRead(AuthorizationPolicy.ProjectGrantSnapshot? grant, BomKind kind) =>
        grant is not null && grant.Allows(PermissionCodes.ProjectView) && grant.Allows(PermissionCodes.ProjectContentView)
        && grant.Allows(ProjectCenterPermissions.Tab("bom")) && grant.Allows(Permission(kind, "view"));
    private static bool CanDelay(AuthorizationPolicy.ProjectGrantSnapshot grant, BomKind kind) =>
        CanRead(grant, kind) && grant.Allows(Permission(kind, "update"));

    public async Task<MaterialReminderSetup> PolicyAsync(Guid company, CancellationToken ct)
    {
        var doc = (await Store.LoadWatchAsync("policy", [company], ct)).SingleOrDefault();
        return new(company, doc?.Version ?? 0, doc == null ? new() : Parse<MaterialReminderPolicy>(doc));
    }

    public async Task<MaterialReminderSetup> SavePolicyAsync(MaterialReminderSetup input, CurrentTenant tenant, CancellationToken ct)
    {
        if (input.CompanyId != tenant.CompanyId || !tenant.HasPermission(PermissionCodes.NotificationRemindersManage))
            throw new UnauthorizedAccessException("无权维护该公司的消息提醒设置。");
        if (input.Policy is null) throw new PdmRuleException("请填写提醒时间。");
        input.Policy.Validate();
        if (!await Store.WriteWatchAsync("policy", tenant.CompanyId, input.Version, Serialize(input.Policy), ct))
            throw new PdmConflictException("提醒设置已有变化，请刷新后重试。");
        await repo.AppendAuditAsync(new(Guid.NewGuid(), clock.GetUtcNow(), tenant.Username, "bom.reminder-policy.update",
            nameof(MaterialReminderPolicy), tenant.CompanyId.ToString(), Serialize(input.Policy)), ct);
        return input with { Version = input.Version + 1 };
    }

    public async Task<DateTimeOffset> ActivationAsync(CancellationToken ct)
    {
        var doc = (await Store.LoadWatchAsync("initial", [Guid.Empty], ct)).SingleOrDefault();
        if (doc is null)
        {
            await Store.WriteWatchAsync("initial", Guid.Empty, 0, Serialize(new MaterialWatchActivation(clock.GetUtcNow())), ct);
            doc = (await Store.LoadWatchAsync("initial", [Guid.Empty], ct)).Single();
        }
        return Parse<MaterialWatchActivation>(doc).At;
    }

    private static bool IsCurrent(MaterialWatch? watch, string? stamp, bool paused) =>
        watch is { Totals: not null, HistoryVersion: >= CurrentHistoryVersion } && watch.Stamp == stamp && watch.Paused == paused;

    public async Task<MaterialWatchDocument> RefreshAsync(Project project, bool paused, MaterialWatchDocument? prior,
        string? sourceStamp, DateTimeOffset activated, CancellationToken ct)
    {
        var today = Today;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = prior is null ? null : Parse<MaterialWatch>(prior);
            var checkHistory = before is null || before.HistoryVersion < CurrentHistoryVersion;
            if (before is not null && IsCurrent(before, sourceStamp, paused))
            {
                Route(project, before);
                return prior!;
            }
            var rows = new List<MaterialChange>();
            var totals = new List<MaterialQuantityTotals>();
            if (sourceStamp != "empty")
            {
                var versions = await repo.ListBomVersionsAsync(project.Id, null, ct);
                var packages = await repo.ListReleasePackagesAsync(project.Id, ct);
                var historical = checkHistory ? await Store.HistoricalItemsAsync(project.Id, activated, ct) : [];
                foreach (var kind in Kinds)
                {
                    var source = await workflow.ReadReleaseRowsAsync(project.Id, kind, ct);
                    if (source.Count == 0) continue;
                    var settings = await repo.FindBomSetConfigurationsAsync(project.Id, kind, ct);
                    var result = Assess(project, kind, source, versions, packages, today, false, settings);
                    totals.Add(result.Totals);
                    foreach (var row in result.Changes)
                        rows.Add(row.ItemIds.Any(historical.Contains)
                            ? row with { Historical = true, Since = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(activated, clock.LocalTimeZone).DateTime) }
                            : row);
                }
            }
            var after = Advance(before, today, paused, sourceStamp ?? before?.Stamp ?? "", rows, calendar) with { Totals = totals.ToArray() };
            var body = Serialize(after);
            if (prior?.Body == body) { Route(project, after); return prior; }
            var version = prior?.Version ?? 0;
            if (await Store.WriteWatchAsync("project", project.Id, version, body, ct))
            {
                Route(project, after);
                return new(project.Id, version + 1, body);
            }
            prior = (await Store.LoadWatchAsync("project", [project.Id], ct)).SingleOrDefault();
        }
        throw new PdmConflictException("物料清单已变化，请刷新后重新核对。");
    }

    private async Task<AuthorizationPolicy.ProjectGrantSnapshot> AccessAsync(Guid id, CurrentTenant user, CancellationToken ct)
    {
        var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repo, id, user.Username, ct);
        if (grant is null || grant.Resource.Project.OrganizationId != user.CompanyId || !grant.Resource.Project.IsActive
            || !Kinds.Any(k => CanRead(grant, k))) throw new UnauthorizedAccessException("无权查看该项目的待发布物料。");
        return grant;
    }

    private async Task<MaterialWatchDocument> CurrentAsync(Project project, CancellationToken ct)
    {
        var stop = (await gate.ReadAsync([project], ct)).GetValueOrDefault(project.Id);
        var prior = (await Store.LoadWatchAsync("project", [project.Id], ct)).SingleOrDefault();
        var stamp = (await Store.SourcesAsync(ct, [project.Id])).SingleOrDefault()?.Stamp ?? "empty";
        return await RefreshAsync(project, ProjectWorkGate.IsStopped(stop), prior, stamp == "" ? null : stamp, await ActivationAsync(ct), ct);
    }

    public async Task<ProjectMaterials> ProjectAsync(Guid id, CurrentTenant user, CancellationToken ct)
    {
        var grant = await AccessAsync(id, user, ct);
        var doc = await CurrentAsync(grant.Resource.Project, ct);
        var view = await RenderAsync([doc], new Dictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot> { [id] = grant }, user, false, ct, current: true);
        return view.SingleOrDefault() ?? new(id, grant.Resource.Project.Code, "", doc.Version, []);
    }

    public async Task DelayAsync(Guid id, MaterialDeferral input, CurrentTenant user, CancellationToken ct)
    {
        var grant = await AccessAsync(id, user, ct);
        var reason = input.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 300 || input.Until <= Today || input.Keys is not { Length: > 0 })
            throw new PdmRuleException("请选择物料，填写不超过300字的延期原因，并选择今天之后的预计发布日期。");
        await gate.RequireRunningAsync(id, ct);
        var doc = await CurrentAsync(grant.Resource.Project, ct);
        var state = Parse<MaterialWatch>(doc);
        var keys = input.Keys.ToHashSet();
        var selected = state.Rows.Where(r => keys.Contains(r.Key)).ToArray();
        if (selected.Any(r => !CanDelay(grant, r.Kind))) throw new UnauthorizedAccessException("无权修改所选物料的提醒。");
        if (doc.Version != input.Version || selected.Length != keys.Count || selected.Any(row => row.Locked))
            throw new PdmConflictException("所选物料或发布状态已变化，请刷新后重新选择。");
        var delay = new MaterialDelay(reason, input.Until, user.Username, clock.GetUtcNow());
        var next = state with { Rows = state.Rows.Select(row => keys.Contains(row.Key) ? row with { Delay = delay } : row).ToArray() };
        if (!await Store.WriteWatchAsync("project", id, input.Version, Serialize(next), ct))
            throw new PdmConflictException("其他人员已更新清单，请刷新后重试。");
        await repo.AppendAuditAsync(new(Guid.NewGuid(), delay.RecordedAt, user.Username, "bom.reminder.defer",
            nameof(Project), id.ToString(), Serialize(new { keys, delay })), ct);
    }

    public async Task<ProjectMaterials[]> ReportAsync(ProjectReportingService.ReportScope scope, CurrentTenant user, CancellationToken ct)
    {
        var ids = scope.Workbench.Projects.Where(p => p.OrganizationId == user.CompanyId).Select(p => p.Id).ToArray();
        var docs = new List<MaterialWatchDocument>();
        foreach (var batch in ids.Chunk(256)) docs.AddRange(await Store.LoadWatchAsync("project", batch, ct));
        return await RenderAsync(docs, scope.Workbench.Grants, user, false, ct);
    }

    private void Route(Project project, MaterialWatch watch) => index.Update(project,
        !watch.Paused && watch.Rows.Any(row => !row.Locked && row.Remaining > 0) ? Participants(project).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : []);

    public async Task<UserNotification[]> MineAsync(CurrentTenant user, CancellationToken ct)
    {
        var candidates = index.For(user);
        if (candidates.Length == 0) return [];
        var docs = await Store.LoadWatchAsync("project", candidates, ct);
        if (docs.Length == 0) return [];
        var resources = (await repo.FindProjectsAsync(docs.Select(doc => doc.Id).ToArray(), ct))
            .Where(p => p.IsActive && p.OrganizationId == user.CompanyId).ToArray();
        var mine = resources.Where(p => Participants(p).Contains(user.Username, StringComparer.OrdinalIgnoreCase)).Select(p => p.Id).ToHashSet();
        if (mine.Count == 0) return [];
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repo, mine, resources, user.Username, ct);
        var visible = await RenderAsync(docs.Where(doc => mine.Contains(doc.Id)), grants, user, true, ct);
        var date = Today;
        return visible.Select(project =>
        {
            var level = project.Rows.Max(row => row.Level);
            // 通知仅汇总本次实际催办且当前用户有权查看的行。
            var text = string.Join("、", project.Rows.GroupBy(r => r.Kind).Select(group => $"{Label(Enum.Parse<BomKind>(group.Key))} {group.Count()} 项"));
            var quantities = $"需求数量 {project.Rows.Sum(r => r.TargetQuantity):0.####} · 已发布数量 {project.Rows.Sum(r => r.PublishedQuantity):0.####} · 审批中数量 {project.Rows.Sum(r => r.InReviewQuantity):0.####} · 待发布数量 {project.Rows.Sum(r => r.Quantity):0.####}";
            var key = $"unreleased:{project.ProjectId:N}:{user.Username}:{date:yyyyMMdd}";
            var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
            var category = level >= 2 ? Category : "BomUnreleasedTodo";
            var status = project.Rows.OrderByDescending(r => r.Level).First().Status;
            return new UserNotification(id, user.Username, category, $"{project.ProjectCode} · 未发布物料 {project.Rows.Length} 项",
                $"{status} · {text}，最长 {project.Rows.Max(r => r.Days)} 个工作日。本次催办合计 {quantities}。点击核对并处理。", project.ProjectId, null, key,
                new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), clock.GetLocalNow().Offset), null)
                { WorkKind = level == 3 ? "exception" : "todo", WorkCount = project.Rows.Length };
        }).ToArray();
    }

    private static IEnumerable<string> Members(Project p, string role) => ApprovalCopyRecipients.ProjectRoleMembers(p, role);
    private static IEnumerable<string> Participants(Project p) =>
        new[] { "Designer", "DesignLead", "ElectricalEngineer", "ElectricalHardware", "ProjectManager" }.SelectMany(role => Members(p, role));

    private async Task<ProjectMaterials[]> RenderAsync(IEnumerable<MaterialWatchDocument> source,
        IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot> grants, CurrentTenant user, bool mine, CancellationToken ct, bool current = false)
    {
        var docs = source.Where(doc => grants.TryGetValue(doc.Id, out var grant) && grant.Resource.Project.OrganizationId == user.CompanyId
            && Kinds.Any(kind => CanRead(grant, kind))).ToArray();
        if (docs.Length == 0) return [];
        var policy = (await PolicyAsync(user.CompanyId, ct)).Policy;
        var today = Today;
        var projects = docs.Select(doc => grants[doc.Id].Resource.Project).ToArray();
        var snapshots = docs.Select(Parse<MaterialWatch>).ToArray();
        var stops = await gate.ReadAsync(projects, ct);
        // 项目清单已经核对。待办和报表不能在后台下一轮扫描前继续显示旧缺口。
        if (!current)
        {
            var stamps = new Dictionary<Guid, string>();
            foreach (var batch in projects.Select(p => p.Id).Chunk(256))
                foreach (var sourceRow in await Store.SourcesAsync(ct, batch)) stamps[sourceRow.ProjectId] = sourceRow.Stamp;
            DateTimeOffset? activation = null;
            for (var i = 0; i < docs.Length; i++)
            {
                var project = projects[i];
                var stamp = stamps.GetValueOrDefault(project.Id, "empty");
                var paused = ProjectWorkGate.IsStopped(stops.GetValueOrDefault(project.Id));
                if (stamp.Length > 0 && IsCurrent(snapshots[i], stamp, paused)) continue;
                activation ??= await ActivationAsync(ct);
                docs[i] = await RefreshAsync(project, paused,
                    docs[i], stamp.Length == 0 ? null : stamp, activation.Value, ct);
                snapshots[i] = Parse<MaterialWatch>(docs[i]);
            }
        }
        // 备料期限只跟随项目交付计划。副计划可复制同名 BOM、装配节点，不能占用子项目回退到主计划的匹配位置。
        var tasks = (await plans.ListPlanTodoSourcesAsync(ct)).Where(plan => plan.AuxiliaryId is null)
            .ToLookup(plan => plan.ProjectId);
        var users = grants[docs[0].Id].Resource.Directory.Users.Where(u => u.IsActive && u.CompanyId == user.CompanyId)
            .GroupBy(u => u.Username, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().DisplayName, StringComparer.OrdinalIgnoreCase);
        var totals = new Dictionary<DateOnly, int>();
        var result = new List<ProjectMaterials>();
        for (var i = 0; i < docs.Length; i++)
        {
            var doc = docs[i];
            var grant = grants[doc.Id];
            var p = grant.Resource.Project;
            var stage = stops.GetValueOrDefault(p.Id);
            if (ProjectWorkGate.IsClosed(stage)) continue;
            var paused = ProjectWorkGate.IsStopped(stage);
            var watch = snapshots[i];
            var leads = Members(p, "DesignLead").Where(users.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var managers = Members(p, "ProjectManager").Where(users.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var tasksForProject = tasks[tasks.Contains(p.Id) ? p.Id : ProjectWorkGate.RootId(p)].SelectMany(plan => plan.Tasks).ToArray();
            var assembly = tasksForProject.Any(t => t.Stage == ProjectPlanStage.Assembly && (t.ActualStart.HasValue || t.PlannedStart <= today));
            var purchase = tasksForProject.Any(t => t.Stage == ProjectPlanStage.MaterialPreparation && t.PlannedStart <= today.AddDays(2));
            var rows = new List<MaterialPendingLine>();
            foreach (var group in watch.Rows.Where(r => r.Remaining > 0 && (!mine || !r.Locked) && CanRead(grant, r.Kind)).GroupBy(r => r.Kind))
            {
                var kind = group.Key;
                var workflowKey = kind == BomKind.Standard ? ProjectPlanWorkflowTask.StandardBom :
                    kind == BomKind.NonStandard ? ProjectPlanWorkflowTask.NonStandardBom : ProjectPlanWorkflowTask.ElectricalBom;
                var planned = tasksForProject.Where(t => t.WorkflowKey == workflowKey || t.Name.Trim() == Label(kind) + "BOM"
                    || kind == BomKind.NonStandard && t.Name.Trim() == "非标件BOM+图纸").ToArray();
                if (planned.Length == 0) planned = tasksForProject.Where(t => t.Name.Trim() == "BOM与长交期物料下发").ToArray();
                var due = planned.Min(t => (DateOnly?)t.PlannedFinish);
                var assigned = (kind == BomKind.Electrical ? Members(p, "ElectricalEngineer").Concat(Members(p, "ElectricalHardware"))
                    : Members(p, "Designer")).Where(users.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (assigned.Length == 0) assigned = leads.Length > 0 ? leads : managers;
                foreach (var item in group)
                {
                    if (!totals.TryGetValue(item.Since, out var raw)) totals[item.Since] = raw = WorkDays(item.Since, today, calendar);
                    var age = Math.Max(0, raw - item.PausedDays - (watch.Paused ? WorkDays(watch.Checked, today, calendar) : 0));
                    var level = Level(item, age, today, policy, paused, due < today, purchase, assembly);
                    var owners = assigned.Length > 1 && item.Editor != null && assigned.Contains(item.Editor, StringComparer.OrdinalIgnoreCase)
                        ? new[] { item.Editor } : assigned;
                    if (mine && (level == 0 || !(owners.Contains(user.Username, StringComparer.OrdinalIgnoreCase)
                        || level >= 2 && leads.Contains(user.Username, StringComparer.OrdinalIgnoreCase)
                        || level >= 3 && managers.Contains(user.Username, StringComparer.OrdinalIgnoreCase)))) continue;
                    var status = item.Locked ? "审批中，待审批结束后处理"
                        : paused ? "项目暂停" : item.Historical && age < CleanupDays ? $"历史清理期剩余 {CleanupDays-age} 个工作日"
                        : item.Delay?.Until > today ? "已延期" : due < today ? "超过下发日期" : assembly ? "装配阶段"
                        : item.Urgent ? item.Reason : level == 3 ? "逾期风险" : purchase ? "即将备料" : level == 2 ? "需提醒" : "待处理";
                    rows.Add(new(item.Key, kind.ToString(), item.Code, item.Name, item.ItemIds, item.Remaining, item.Reason, item.Since,
                        age, level, status, owners.Select(owner => users.GetValueOrDefault(owner) is { Length: > 0 } name ? name : "姓名待补充").ToArray(),
                        owners, due, item.Delay?.Until, item.Delay?.Reason, !item.Locked && !paused && CanDelay(grant, kind), item.PackageId, item.Historical,
                        item.TargetQuantity, item.PublishedQuantity, item.InReviewQuantity, item.Locked));
                }
            }
            if (rows.Count != 0 || current) result.Add(new(p.Id, p.Code, p.ExecutionUnitName ?? grant.Resource.Root.ExecutionUnitName ?? "未分配",
                doc.Version, rows.OrderByDescending(r => r.Level).ThenByDescending(r => r.Days).ToArray())
            {
                Totals = mine ? [] : (watch.Totals ?? []).Where(t => CanRead(grant, t.Kind)).ToArray()
            });
        }
        return result.OrderByDescending(p => p.Rows.Max(r => (int?)r.Days)).ThenBy(p => p.ProjectCode).ToArray();
    }
}
