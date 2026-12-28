using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record PreviewProductionPackage(string Action);
public sealed record ControlProductionPackage(string Action, long ExpectedRowVersion, Guid RequestId,
    string Reason, string? Disposition = null);
public sealed record ProductionPackageImpact(Guid ReleasePackageId, string PackageNumber, string Action, long RowVersion,
    int LineCount, int LotCount, decimal RemainingQuantity, decimal IssuedQuantity, bool RequiresDisposition,
    IReadOnlyList<string> Blockers, string TargetStatus);
public sealed record ProductionPackageEvent(Guid RequestId, string Action, string PreviousStatus, string TargetStatus,
    string Reason, string? Disposition, string Actor, string ActorName, DateTimeOffset OccurredAt,
    decimal RemainingQuantity, decimal IssuedQuantity);

public static partial class ProductionTrackingRules
{
    public static bool IsActive(ProductionTrackingState state) => state.FlowStatus == "Active";
    public static bool IsTerminal(ProductionTrackingState state) => state.FlowStatus is "Offline" or "Cancelled";
    public static string FlowStatusText(ProductionTrackingState state) => state.FlowStatus switch
    {
        "Paused" => "已暂停",
        "Offline" => "线下执行",
        "Cancelled" => "已取消",
        "Active" => "跟踪中",
        _ => "跟踪状态异常"
    };
    public static string InactiveHint(ProductionTrackingState state) => state.FlowStatus switch
    {
        "Paused" => "该发布包已整包暂停，请先恢复整包再办理生产操作。",
        "Offline" => "该发布包已转线下执行，重新纳入制造跟踪后才可办理。",
        "Cancelled" => "该发布包已取消剩余生产需求，仅可查看历史。",
        "Active" => "",
        _ => "无法确认发布包的制造跟踪状态，请刷新后重试。"
    };
    public static void RequireActive(ProductionTrackingState state)
    {
        if (!IsActive(state)) throw new PdmRuleException(InactiveHint(state));
    }
}

public sealed partial class ProductionTrackingService
{
    private static ProductionTrackingState AutomaticOffline(ProductionTrackingState initial) => initial with
    {
        FlowStatus = "Offline",
        PackageEvents = [new(Guid.Empty, "Offline", "Active", "Offline", "发布时公司未启用制造流程跟踪。",
            null, "", "系统自动处理", initial.PublishedAt, initial.Lines.Sum(x => x.RequiredQuantity), 0)]
    };

    private static string PackagePermission(string action) => action switch
    {
        "Pause" or "Resume" => PermissionCodes.ProductionFlowControl,
        "Offline" or "Reopen" => PermissionCodes.ProductionTrackingManage,
        "Cancel" => PermissionCodes.ProductionPackageCancel,
        _ => throw new PdmRuleException("请选择有效的整包操作。")
    };

    private static string[] Transitions(ProductionTrackingState state) => state.FlowStatus switch
    {
        "Active" => ["Pause", "Offline", "Cancel"],
        "Paused" => ["Resume", "Offline", "Cancel"],
        "Offline" => ["Reopen"],
        _ => []
    };

    private static string TargetStatus(ProductionTrackingState state, string action) => action switch
    {
        "Pause" => "Paused",
        "Offline" => "Offline",
        "Cancel" => "Cancelled",
        "Reopen" when state.PackageEvents.LastOrDefault(item => item.Action == "Offline")?.PreviousStatus == "Paused" => "Paused",
        _ => "Active"
    };

    private static bool PendingChange(ProductionTrackingState state) =>
        state.Lots.Any(lot => lot.Frozen && ProductionTrackingRules.OutstandingForChange(state, lot) > 0
            && !state.RevisionDecisions.Any(d => d.OldLotId == lot.Id && d.ChangedReleasePackageId == lot.FrozenByReleasePackageId))
        || state.Lines.Any(line => line.ReleaseDemandLimit.HasValue
            && ProductionTrackingRules.Assigned(state, line.Id) > ProductionTrackingRules.EffectiveDemand(state, line));

    private static IReadOnlyList<string> PackageActions(ProductionTrackingState state, IReadOnlyCollection<string> permissions)
    {
        if (!permissions.Contains(PermissionCodes.ProjectContentView) || state.FlowStatus == "Cancelled") return [];
        var options = Transitions(state).Where(action => permissions.Contains(PackagePermission(action))).ToArray();
        if (options.Length == 0) return [];
        if (state.FlowStatus != "Active" || state.Lines.Any(line =>
            ProductionTrackingRules.EffectiveDemand(state, line) > ProductionTrackingRules.Issued(state, line.Id))
            || PendingChange(state)) return options;
        return [];
    }

    private static ProductionPackageImpact PackageImpact(ProductionTrackingRecord record, string action)
    {
        var state = record.State;
        var blockers = new List<string>();
        if (!Transitions(state).Contains(action)) blockers.Add("当前整包状态不能执行该操作，请刷新后重新选择。");
        var issued = 0m;
        var remaining = 0m;
        foreach (var line in state.Lines)
        {
            var used = ProductionTrackingRules.Issued(state, line.Id);
            issued += used;
            remaining += Math.Max(0, ProductionTrackingRules.EffectiveDemand(state, line) - used);
        }
        var pending = PendingChange(state);
        if (pending && action is "Cancel" or "Offline") blockers.Add("存在未处理的图纸或数量变更，请先完成变更处置。");
        if (!pending && remaining == 0 && action is not ("Resume" or "Reopen"))
            blockers.Add("该发布包已无剩余生产需求。");
        var disposition = action is "Offline" or "Cancel" && (state.Lots.Any(lot =>
            lot.Route == "External" && ProductionTrackingRules.OutstandingForChange(state, lot) > 0)
            || state.Movements.Any(m => m.Kind is not ("Assigned" or "Scheduled" or "PromiseChanged" or "AllocationChanged"
                or "Pause" or "Resume" or "Cancelled" or "TaskCancelled" or "Transferred")));
        return new(state.ReleasePackageId, state.PackageNumber, action, record.RowVersion, state.Lines.Count,
            state.Lots.Count, remaining, issued, disposition, blockers, TargetStatus(state, action));
    }

    private async Task<ProductionTrackingRecord> ReadPackageControlAsync(Guid id, string action, string actor,
        UserRole role, CancellationToken ct)
    {
        var permission = PackagePermission(action);
        var package = await repository.FindReleasePackageAsync(id, ct) ?? throw new PdmNotFoundException("发布包不存在。");
        var project = await RequireProjectAsync(package.ProjectId, actor, role, ct);
        var permissions = await scanService.ControlPermissionsAsync(project.Id, actor, ct);
        if (!permissions.Contains(PermissionCodes.ProjectContentView) || !permissions.Contains(permission))
            throw new UnauthorizedAccessException("当前账号无权对该项目执行所选整包操作。");
        if (package.State != ReleasePackageState.Published || !TrackedScope(package.Scope))
            throw new PdmRuleException("仅可处理已发布且纳入制造跟踪的发布包。");
        // 预览不补建跟踪单，不以展示用的岗位或路线投影覆盖原始记录。
        var current = await store.FindAsync(id, ct) ?? throw new PdmNotFoundException("未找到该发布包的制造跟踪记录，请刷新发布跟踪。");
        if (current.State.ProjectId != project.Id || current.State.CompanyId != (project.OrganizationId ?? TenantContext.CompanyId ?? Guid.Empty))
            throw new UnauthorizedAccessException("发布包与当前公司或项目不一致。");
        return current;
    }

    public async Task<ProductionPackageImpact> PreviewPackageControlAsync(Guid id, PreviewProductionPackage input,
        string actor, UserRole role, CancellationToken ct) =>
        PackageImpact(await ReadPackageControlAsync(id, input.Action, actor, role, ct), input.Action);

    public async Task<ProductionTrackingRecord> ControlPackageAsync(Guid id, ControlProductionPackage input,
        string actor, UserRole role, CancellationToken ct)
    {
        if (input.RequestId == Guid.Empty || input.ExpectedRowVersion <= 0 || string.IsNullOrWhiteSpace(input.Reason))
            throw new PdmRuleException("请先预览影响范围并填写操作原因。");
        var current = await ReadPackageControlAsync(id, input.Action, actor, role, ct);
        var reason = input.Reason.Trim();
        var disposition = string.IsNullOrWhiteSpace(input.Disposition) ? null : input.Disposition.Trim();
        bool Applied(ProductionTrackingRecord record)
        {
            var existing = record.State.PackageEvents.FirstOrDefault(e => e.RequestId == input.RequestId);
            if (existing is null) return false;
            if (existing.Action != input.Action || existing.Actor != actor || existing.Reason != reason || existing.Disposition != disposition)
                throw new PdmConflictException("操作编号已用于其他整包处理，请刷新后重试。");
            return true;
        }
        if (Applied(current)) return current;
        const string conflict = "发布包状态已变化，请重新预览并核对剩余数量。";
        if (current.RowVersion != input.ExpectedRowVersion) throw new PdmConflictException(conflict);
        if (current.State.Scope != ReleaseScope.Nameplate && input.Action != "Pause")
        {
            // 发布通知可能晚于审批提交。仅在存在后续批次时补核变更，不能拿旧预览覆盖减量或冻结。
            var releases = await repository.ListReleasePackagesAsync(current.State.ProjectId, ct);
            if (releases.Any(p => p.Id != id && p.PublishedAt >= current.State.PublishedAt
                && p.State == ReleasePackageState.Published && p.Scope is ReleaseScope.NonStandardSupplement or ReleaseScope.NonStandardWithDrawing))
            {
                var project = await RequireProjectAsync(current.State.ProjectId, actor, role, ct);
                var refreshed = await EnsureProjectAsync(project, ct, releases);
                if (refreshed.FirstOrDefault(r => r.State.ReleasePackageId == id)?.RowVersion != current.RowVersion)
                    throw new PdmConflictException(conflict);
            }
        }
        var impact = PackageImpact(current, input.Action);
        if (impact.Blockers.Count > 0) throw new PdmRuleException(string.Join("", impact.Blockers));
        if (impact.RequiresDisposition && disposition is null)
            throw new PdmRuleException("请填写在制品、外协或已检实物的处置说明。");
        var state = current.State;
        var user = await repository.FindUserAsync(actor, ct);
        var entry = new ProductionPackageEvent(input.RequestId, input.Action, state.FlowStatus, impact.TargetStatus,
            reason, disposition, actor, string.IsNullOrWhiteSpace(user?.DisplayName) ? "姓名待补充" : user.DisplayName,
            clock.GetUtcNow(), impact.RemainingQuantity, impact.IssuedQuantity);
        var updated = new ProductionTrackingRecord(state with
        {
            FlowStatus = impact.TargetStatus,
            PackageEvents = [.. state.PackageEvents, entry]
        }, current.RowVersion + 1);
        ct.ThrowIfCancellationRequested();
        var saved = input.Action == "Reopen" && state.Lots.Any(lot => lot.Schedule.Count > 0)
            ? await store.SaveScheduleAsync(updated, current.RowVersion, ct)
            : await store.SaveAsync(updated, current.RowVersion, ct);
        if (saved) return updated;
        var actual = await store.FindAsync(id, ct);
        if (actual is not null && Applied(actual)) return actual;
        throw new PdmConflictException(conflict);
    }
}
