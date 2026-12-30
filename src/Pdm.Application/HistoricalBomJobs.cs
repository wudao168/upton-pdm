using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record HistoricalBomStart(Guid CompanyId, Guid? ProjectId, string Action, HistoricalBomSelection[] Projects,
    int BatchSize = HistoricalBomService.BatchSize);
public sealed record HistoricalBomQuery(Guid CompanyId, Guid? ProjectId = null, long? KnownVersion = null, bool Incremental = false);
public sealed record HistoricalBomProgress(Guid Id, Guid CompanyId, Guid? ProjectId, string Action, int BatchSize, string Status,
    int Total, int Processed, int Succeeded, int Failed, long Version, string Message, DateTimeOffset UpdatedAt,
    Guid[]? ProjectIds, HistoricalBomRow[]? Rows, bool Incremental);

// 只持久化发起人身份、授权时选择的项目和核对结果。令牌、角色及权限不入队。
public sealed record HistoricalBomJob(Guid Id, Guid CompanyId, Guid? ProjectId, Guid UserId, string Actor, string Action,
    int BatchSize, int Total, DateTimeOffset UpdatedAt, long Version = 1, string Status = "queued", string Message = "等待执行",
    int Processed = 0, int Failed = 0, long ResetVersion = 1, DateTimeOffset? LeaseUntil = null)
{
    public bool Active => Status is "queued" or "running" or "pausing" or "paused";
    public HistoricalBomProgress Progress(Guid[]? ids, HistoricalBomRow[]? rows, bool incremental = false) =>
        new(Id, CompanyId, ProjectId, Action, BatchSize, Status, Total, Processed, Processed - Failed, Failed,
            Version, Message, UpdatedAt, ids, rows, incremental);
}

public sealed record HistoricalBomInput(HistoricalBomSelection Selection, string ProjectCode, string Name,
    HistoryDetailChoice[]? Details = null);

public sealed class HistoryDetailSchedule
{
    public bool Enabled { get; init; }
    public bool CheckOnly { get; init; } = true;
    public Guid CompanyId { get; init; }
    public Guid ActorId { get; init; }
    public string Actor { get; init; } = "";
    public Guid[] Projects { get; init; } = [];
    public int IntervalMinutes { get; init; } = 1440;
    public bool Ready => Enabled && CompanyId != Guid.Empty && ActorId != Guid.Empty
        && !string.IsNullOrWhiteSpace(Actor) && Projects.Length > 0;
}
public interface IHistoricalBomJobs
{
    Task<HistoricalBomJob?> FindHistoryJobAsync(Guid company, Guid user, Guid? project, Guid? job, CancellationToken ct);
    Task<HistoricalBomJob?> PendingHistoryJobAsync(DateTimeOffset now, CancellationToken ct);
    Task<Guid[]> HistoryJobIdsAsync(Guid id, CancellationToken ct);
    Task<HistoricalBomInput[]> NextHistoryInputsAsync(Guid id, int limit, CancellationToken ct);
    Task<HistoricalBomRow[]> HistoryJobRowsAsync(Guid id, long after, long through, CancellationToken ct);
    // 以 Version-1 为条件，原子保存进度、明细和审计。仅重试时清空失败明细。
    Task<bool> SaveHistoryJobAsync(HistoricalBomJob job, HistoricalBomInput[]? inputs, HistoricalBomRow[]? rows,
        bool retry, AuditEntry? audit, CancellationToken ct);
}

public sealed class HistoricalBomJobs(IPdmRepository repository, HistoricalBomService service, TimeProvider clock,
    HistoricalDetailService? details = null, HistoryDetailSchedule? schedule = null)
{
    // 独立队列范围，表头接口不能查看或控制明细任务。
    private static readonly Guid DetailScope = new("6ed7f916-632a-438a-a5c8-e2af91563c45");
    private IHistoricalBomJobs Store => (IHistoricalBomJobs)repository;
    private DateTimeOffset Now => clock.GetUtcNow();
    private static readonly TimeSpan BatchTimeout = TimeSpan.FromMinutes(4);

    private async Task<UserAccount> AccountAsync(string username, Guid userId, CancellationToken ct)
    {
        var user = await repository.FindUserAsync(username, ct);
        if (user is not { IsActive: true } || user.Id != userId || user.RequiresPasswordChangeAtSignIn)
            throw new UnauthorizedAccessException("任务发起账号已失效或需重新登录，请核对账号状态。");
        return user;
    }

    private Task<UserAccount> CallerAsync(Guid company, CancellationToken ct)
    {
        if (TenantContext.Current is not { } tenant || tenant.CompanyId != company || company == Guid.Empty)
            throw new UnauthorizedAccessException("请先选择正确的公司。");
        return AccountAsync(tenant.Username, tenant.UserId, ct);
    }

    private async Task<Project[]> CheckAsync(Guid company, Guid? project, Guid[] ids, UserAccount user, CancellationToken ct)
    {
        if (project == DetailScope && details is not null)
            return (await details.AccessAsync(company, ids, user.Username, user.Role, ct)).Values.Select(pair => pair.Project).ToArray();
        var scope = project is Guid root && !ids.Contains(root) ? [.. ids, root] : ids;
        var resources = await service.AllowedAsync(company, user.Username, user.Role, scope, ct);
        if (project.HasValue && resources.Any(p => p.Id != project && p.RootProjectId != project && p.ParentProjectId != project))
            throw new UnauthorizedAccessException("请选择当前项目及其子项目。");
        return resources;
    }

    private static AuditEntry Audit(HistoricalBomJob job, string action) =>
        new(Guid.NewGuid(), job.UpdatedAt, job.Actor, job.ProjectId == DetailScope ? $"bom.history.detail.job.{action}" : $"bom.header.history.job.{action}", nameof(HistoricalBomJob), job.Id.ToString(),
            $"公司 {job.CompanyId}，{(job.ProjectId == DetailScope ? "同步明细" : job.Action == "confirm" ? "关联" : "核对")}历史 BOM，" +
            $"共 {job.Total} 个项目，每批 {job.BatchSize} 个，已处理 {job.Processed} 个，失败 {job.Failed} 个。{job.Message}");

    public async Task<HistoricalBomProgress> StartAsync(HistoricalBomStart request, CancellationToken ct)
    {
        var user = await CallerAsync(request.CompanyId, ct);
        if (request.ProjectId == DetailScope || request.Action is not ("preview" or "confirm") || request.BatchSize is < 1 or > HistoricalBomService.BatchSize)
            throw new PdmRuleException($"请选择核对或关联操作，每批 1 至 {HistoricalBomService.BatchSize} 个项目。");
        if (request.Projects is not { Length: > 0 } || request.Projects.Any(p => p is null || p.ProjectId == Guid.Empty ||
            p.Choices is not null && (p.Choices.Count > 4 || p.Choices.Any(k => k.Key.Length > 24 ||
                string.IsNullOrWhiteSpace(k.Value) || !HistoricalBomService.ValidKey(k.Value))) ||
            request.Action == "confirm" && (p.Stamp?.Length != 64 || !p.Stamp.All(char.IsAsciiHexDigit))))
            throw new PdmRuleException("请选择历史项目，关联前请先核对并确认选择。");
        var ids = request.Projects.Select(p => p.ProjectId).ToArray();
        var imported = await ((IHistoricalBomStore)repository).HistoricalProjectIdsAsync(request.CompanyId, ct);
        if (ids.Length > imported.Length || ids.Distinct().Count() != ids.Length || ids.Except(imported).Any())
            throw new PdmRuleException("请选择当前公司不同的历史导入项目。");
        var projects = (await CheckAsync(request.CompanyId, request.ProjectId, ids, user, ct)).ToDictionary(p => p.Id);
        var inputs = request.Projects.Select(p => new HistoricalBomInput(request.Action == "confirm" ? p : p with { Stamp = null },
            projects[p.ProjectId].Code, projects[p.ProjectId].Name)).ToArray();
        var job = new HistoricalBomJob(Guid.NewGuid(), request.CompanyId, request.ProjectId, user.Id, user.Username,
            request.Action, request.BatchSize, ids.Length, Now);
        if (!await Store.SaveHistoryJobAsync(job, inputs, null, false, Audit(job, "start"), ct))
            throw new PdmConflictException("当前范围已有进行中或已暂停的任务，请刷新后查看。");
        return job.Progress(ids, []);
    }

    public async Task<HistoricalBomProgress?> QueryAsync(HistoricalBomQuery request, Guid? id, string? command, CancellationToken ct)
    {
        var user = await CallerAsync(request.CompanyId, ct);
        if (request.ProjectId == DetailScope) throw new UnauthorizedAccessException("明细任务请从历史明细入口处理。");
        return await ProgressAsync(request, id, command, user, ct);
    }

    public async Task<HistoricalBomProgress?> DetailProgressAsync(Guid company, Guid? id, string? command, CancellationToken ct)
    {
        var user = await CallerAsync(company, ct);
        return await ProgressAsync(new(company, DetailScope), id, command, user, ct);
    }

    private async Task<HistoricalBomProgress?> ProgressAsync(HistoricalBomQuery request, Guid? id, string? command, UserAccount user, CancellationToken ct)
    {
        var job = await Store.FindHistoryJobAsync(request.CompanyId, user.Id, request.ProjectId, id, ct);
        if (job is null)
        {
            await CheckAsync(request.CompanyId, request.ProjectId, [], user, ct);
            if (id.HasValue) throw new PdmNotFoundException("未找到当前账号在该范围的历史 BOM 任务。");
            return null;
        }
        var known = command is null && id.HasValue ? request.KnownVersion : null;
        var delta = request.Incremental && known >= job.ResetVersion && known <= job.Version;
        var unchanged = known == job.Version;
        var ids = unchanged || delta ? null : await Store.HistoryJobIdsAsync(job.Id, ct);
        var rows = unchanged || command is not null ? null : await Store.HistoryJobRowsAsync(job.Id, delta ? known!.Value : 0, job.Version, ct);
        await CheckAsync(job.CompanyId, job.ProjectId, ids ?? rows?.Select(r => r.ProjectId).ToArray() ?? [], user, ct);
        if (command is null) return job.Progress(ids, rows, delta);
        // 全量复核期间可能已执行完若干批次。任务项目清单不可变，按最新进度提交暂停。
        if (command == "pause")
            job = await Store.FindHistoryJobAsync(job.CompanyId, user.Id, job.ProjectId, job.Id, ct)
                ?? throw new PdmNotFoundException("未找到历史 BOM 任务。");
        var next = job with { UpdatedAt = Now, Version = job.Version + 1 };
        next = command switch
        {
            "pause" when job.Status == "running" => next with { Status = "pausing", Message = "当前批次完成后暂停" },
            "pause" when job.Status == "queued" => next with { Status = "paused", Message = "已暂停" },
            "resume" when job.Status == "paused" => next with { Status = "queued", Message = "等待继续" },
            "retry" when job.Status == "failed" => next with { Status = "queued", Message = "等待重试未成功的项目",
                Processed = job.Processed - job.Failed, Failed = 0, ResetVersion = next.Version },
            _ => throw new PdmConflictException("任务状态已变化，请刷新后重试。")
        };
        if (!await Store.SaveHistoryJobAsync(next, null, null, command == "retry", Audit(next, command), ct))
            throw new PdmConflictException("任务进度已更新或已有进行中的任务，请刷新后重试。");
        return next.Progress(ids, await Store.HistoryJobRowsAsync(next.Id, 0, next.Version, ct));
    }

    private static HistoricalBomRow[] Fail(HistoricalBomInput[] inputs, string message) =>
        inputs.Select(p => new HistoricalBomRow(p.Selection.ProjectId, p.ProjectCode, p.Name, "failed", message, [], [], 0, null)).ToArray();

    public async Task<HistoricalBomProgress> StartDetailsAsync(Guid company, HistoryDetailRequest[] requests, CancellationToken ct,
        bool scheduled = false)
    {
        var user = await CallerAsync(company, ct);
        if (details is null || requests is not { Length: > 0 } || requests.Any(r => r is null || r.CompanyId != company
            || !scheduled && (r.Choices is not { Length: > 0 and <= 3 } || r.Choices.Any(c => c is null || c.Codes is not {Length: > 0}
                || c.Stamp?.Length != 64 || c.Codes.Any(code => string.IsNullOrEmpty(code) || !HistoricalBomService.ValidKey(code))))))
            throw new PdmRuleException("请先核对所选项目的明细。");
        var ids = requests.Select(r => r.ProjectId).ToArray();
        if (ids.Distinct().Count() != ids.Length || ids.Except(await ((IHistoricalBomStore)repository).HistoricalProjectIdsAsync(company, ct)).Any())
            throw new PdmRuleException("请指定本公司的历史项目，不能重复选择。");
        var allowed = await details.AccessAsync(company, ids, user.Username, user.Role, ct);
        var inputs = requests.Select(r =>
        {
            var (project, grant) = allowed[r.ProjectId];
            if (!scheduled && r.Choices!.Any(c => !HistoricalDetailService.Kinds.Contains(c.Kind) || !HistoricalDetailService.Allows(grant, c.Kind)))
                throw new UnauthorizedAccessException("项目专业授权已变化。");
            return new HistoricalBomInput(new(project.Id), project.Code, project.Name, r.Choices);
        }).ToArray();
        var action = !scheduled ? "details" : schedule?.CheckOnly == false ? "auto-details" : "check-details";
        var job = new HistoricalBomJob(Guid.NewGuid(), company, DetailScope, user.Id, user.Username, action, 1, ids.Length, Now);
        if (!await Store.SaveHistoryJobAsync(job, inputs, null, false, Audit(job, "start"), ct))
            throw new PdmConflictException("已有明细任务正在运行或暂停，请先处理。");
        return job.Progress(ids, []);
    }

    internal async Task<bool> ScheduleAsync(Func<UserAccount, Guid, CancellationToken, Task<CurrentTenant>> resolve, CancellationToken ct)
    {
        if (schedule is not { Ready: true } || details is null) return false;
        var prior = await Store.FindHistoryJobAsync(schedule.CompanyId, schedule.ActorId, DetailScope, null, ct);
        if (prior is not null && (prior.Active || prior.UpdatedAt.AddMinutes(Math.Clamp(schedule.IntervalMinutes, 15, 525600)) > Now)) return false;
        var original = TenantContext.Current;
        try
        {
            var user = await AccountAsync(schedule.Actor, schedule.ActorId, ct);
            var tenant = await resolve(user, schedule.CompanyId, ct);
            TenantContext.Set(tenant with { Authorization = null });
            await StartDetailsAsync(schedule.CompanyId, schedule.Projects.Select(id => new HistoryDetailRequest(schedule.CompanyId, id)).ToArray(), ct, true);
            return true;
        }
        finally { if (original is null) TenantContext.Clear(); else TenantContext.Set(original); }
    }

    private async Task<HistoricalBomRow[]> ExecuteAsync(HistoricalBomJob job, HistoricalBomInput[] inputs, UserAccount user, CancellationToken ct)
    {
        try
        {
            if (job.ProjectId == DetailScope)
            {
                var input = inputs.Single();
                var id = input.Selection.ProjectId;
                var automatic = job.Action is "auto-details" or "check-details";
                if (details is null || automatic && (schedule is not { Ready: true } || schedule.ActorId != job.UserId
                    || schedule.CompanyId != job.CompanyId || !schedule.Projects.Contains(id) || job.Action == "auto-details" && schedule.CheckOnly))
                    return Fail(inputs, "自动同步已关闭或范围已变化，本项未执行。");
                var result = await details.RunAsync(new(job.CompanyId, id, Choices: input.Details),
                    user.Username, user.Role, job.Action != "check-details", ct, automatic);
                var count = input.Details?.Sum(c => c.Codes.Length) ?? result.Sum(p => p.Rows.Count(r => r.Action == "新增"));
                var note = job.Action == "check-details" ? $"只读核对，待新增 {count} 行，异常或差异 {result.Sum(p => p.Rows.Count(r => r.Action is "变化" or "异常" or "来源缺行") + (p.Issue is null ? 0 : 1))} 项。"
                    : result.Length == 0 ? "无可安全自动导入的空表，请人工核对。" : $"已同步 {count} 行。";
                return [new(id, input.ProjectCode, input.Name, "done", note, [], [], count, null)];
            }
            return await service.RunAsync(new(job.CompanyId, inputs.Select(p => p.Selection).ToArray()),
                job.Action == "confirm", user.Username, user.Role, ct);
        }
        catch (PdmConflictException ex) when (inputs.Length == 1) { return Fail(inputs, ex.Message); }
        catch (PdmConflictException)
        {
            // 锁定复核发现项目发生变化时，仅拆分失败的原子批次；接口故障不逐项重复请求。
            var mid = inputs.Length / 2;
            var left = await ExecuteAsync(job, inputs[..mid], user, ct);
            var right = await ExecuteAsync(job, inputs[mid..], user, ct);
            return [.. left, .. right];
        }
        catch (PdmRuleException ex) { return Fail(inputs, ex.Message); }
    }

    public async Task<bool> ProcessNextAsync(Func<UserAccount, Guid, CancellationToken, Task<CurrentTenant>> resolve,
        CancellationToken ct)
    {
        var job = await Store.PendingHistoryJobAsync(Now, ct);
        if (job is null) return await ScheduleAsync(resolve, ct);
        if (job.Status == "pausing")
        {
            var paused = job with { Status = "paused", Message = "已暂停", LeaseUntil = null, Version = job.Version + 1, UpdatedAt = Now };
            return await Store.SaveHistoryJobAsync(paused, null, null, false, Audit(paused, "paused"), ct);
        }
        var claim = job with { Status = "running", Message = job.Action == "confirm" ? "正在复核并关联" : "正在核对",
            LeaseUntil = Now + BatchTimeout + TimeSpan.FromMinutes(1), Version = job.Version + 1, UpdatedAt = Now };
        if (!await Store.SaveHistoryJobAsync(claim, null, null, false, null, ct)) return false;
        var original = TenantContext.Current;
        HistoricalBomRow[] rows = [];
        string? error = null;
        try
        {
            TenantContext.Clear();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(BatchTimeout);
            var token = timeout.Token;
            var user = await AccountAsync(job.Actor, job.UserId, token);
            var tenant = await resolve(user, job.CompanyId, token);
            if (tenant.CompanyId != job.CompanyId || tenant.UserId != job.UserId)
                throw new UnauthorizedAccessException("账号或公司已变化，请重新核对。");
            TenantContext.Set(tenant with { Authorization = null });
            var inputs = await Store.NextHistoryInputsAsync(job.Id, job.BatchSize, token);
            if (inputs.Length == 0) throw new PdmRuleException("未找到待处理的项目，请重新核对。");
            if (job.ProjectId.HasValue)
                await CheckAsync(job.CompanyId, job.ProjectId, inputs.Select(p => p.Selection.ProjectId).ToArray(), user, token);
            rows = await ExecuteAsync(job, inputs, user, token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { error = "本批核对超时，请重试未完成的项目。"; }
        catch (UnauthorizedAccessException) { error = "发起账号、公司或项目权限已变化，任务已停止。请核对授权。"; }
        catch (PdmRuleException ex) { error = ex.Message; }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("历史 BOM 任务 {0} 执行失败：{1}", job.Id, ex);
            error = "本批执行未完成，请核对服务日志后重试。";
        }
        finally
        {
            if (original is null) TenantContext.Clear();
            else TenantContext.Set(original);
        }
        // 暂停可能与当前批次同时到达。只允许同一批的执行者提交结果。
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var current = attempt == 0 ? claim : await Store.FindHistoryJobAsync(job.CompanyId, job.UserId, job.ProjectId, job.Id, ct);
            if (current is null || current.Version != claim.Version + attempt || attempt == 1 && current.Status != "pausing") break;
            var count = job.Processed + rows.Length;
            var failed = job.Failed + rows.Count(r => r.State == "failed");
            var status = error is not null ? "failed" : count == job.Total ? failed > 0 ? "failed" : "completed" :
                current.Status == "pausing" ? "paused" : "queued";
            var message = error ?? (status switch
            {
                "failed" => $"有 {failed} 个项目未成功，可单独重试失败项。",
                "completed" when job.ProjectId == DetailScope => "明细任务已完成",
                "completed" => job.Action == "confirm" ? "关联完成" : "核对完成，请预览后选择需要关联的项目。",
                "paused" => "已暂停",
                _ => "等待下一批"
            });
            var next = current with { Status = status, UpdatedAt = Now, Version = current.Version + 1, Processed = count,
                Failed = failed, LeaseUntil = null, Message = message };
            if (await Store.SaveHistoryJobAsync(next, null, rows, false, status == "queued" ? null : Audit(next, status), ct)) break;
        }
        return true;
    }
}
