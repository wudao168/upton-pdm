using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class InMemoryProjectPlanningRepository(InMemoryPdmRepository? notificationsRepository = null) : IProjectPlanningRepository
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, ProjectPlanTemplate> templates = [];
    private readonly Dictionary<Guid, ProjectPlan> plans = [];
    private readonly Dictionary<Guid, ProjectWorkControl> workControls = [];
    private readonly List<ProjectPlanVersion> versions = [];

    public Task<IReadOnlyList<ProjectPlanTemplate>> ListTemplatesAsync(bool includeInactive, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<ProjectPlanTemplate>>(templates.Values.Where(item => includeInactive || item.IsActive).OrderBy(item => item.Name).ToArray());
    }

    public Task<ProjectPlanTemplate?> FindTemplateAsync(Guid templateId, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(templates.GetValueOrDefault(templateId));
    }

    public Task<ProjectPlanTemplate> SaveTemplateAsync(ProjectPlanTemplate template, long? expectedRowVersion, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var current = templates.GetValueOrDefault(template.Id);
            if (current is null && expectedRowVersion is not null) throw new PdmConflictException("计划模板已不存在，请刷新后重试。");
            if (current is not null && current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划模板已被其他用户修改，请刷新后重试。");
            var saved = template with { RowVersion = (current?.RowVersion ?? 0) + 1 };
            templates[saved.Id] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task<ProjectPlan?> FindAuxiliaryPlanAsync(Guid projectId, Guid planId, CancellationToken ct)
    {
        lock (gate)
            return Task.FromResult(plans.GetValueOrDefault(planId) is { IsDeleted: false, Auxiliary: not null } plan
                && plan.ProjectId == projectId ? plan : null);
    }

    public Task<IReadOnlyList<ProjectPlan>> ListAuxiliaryPlansAsync(IReadOnlyCollection<Guid>? projectIds, CancellationToken ct)
    {
        lock (gate)
            return Task.FromResult<IReadOnlyList<ProjectPlan>>(plans.Values.Where(p => p.Auxiliary is not null && !p.IsDeleted
                && (projectIds is null || projectIds.Contains(p.ProjectId))).ToArray());
    }

    public Task<ProjectPlan?> FindPlanAsync(Guid projectId, CancellationToken cancellationToken, bool includeDeleted = false)
    {
        lock (gate)
        {
            var plan = plans.Values.FirstOrDefault(item => item.Auxiliary is null && item.ProjectId == projectId && (includeDeleted || !item.IsDeleted));
            return Task.FromResult(plan is null ? null : ProjectPlanBaseline.RestorePendingDraft(plan));
        }
    }

    public Task<IReadOnlyList<ProjectPlan>> ListPlansAsync(IReadOnlyCollection<Guid>? projectIds, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var filter = projectIds?.ToHashSet();
            return Task.FromResult<IReadOnlyList<ProjectPlan>>(plans.Values.Where(item => item.Auxiliary is null && !item.IsDeleted && (filter is null || filter.Contains(item.ProjectId)))
                .Select(ProjectPlanBaseline.RestorePendingDraft).ToArray());
        }
    }

    public Task<IReadOnlyDictionary<Guid, string>> ListStoppedStagesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        lock (gate)
        {
            var ids = projectIds.ToHashSet();
            var stages = plans.Values.Where(plan => plan.Auxiliary is null && !plan.IsDeleted && ids.Contains(plan.ProjectId) &&
                    !workControls.ContainsKey(plan.ProjectId) && ProjectWorkGate.IsStopped(plan.ManualStage))
                .ToDictionary(plan => plan.ProjectId, plan => plan.ManualStage!);
            foreach (var id in ids)
                if (workControls.GetValueOrDefault(id)?.Stage is { } stage) stages[id] = stage;
            return Task.FromResult<IReadOnlyDictionary<Guid, string>>(stages);
        }
    }

    public Task<ProjectWorkControl?> FindWorkControlAsync(Guid projectId, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(workControls.GetValueOrDefault(projectId));
    }

    public Task<ProjectWorkControl> SaveWorkControlAsync(ProjectWorkControl control, CancellationToken ct)
    {
        lock (gate)
        {
            var current = workControls.GetValueOrDefault(control.ProjectId);
            if ((current?.RowVersion ?? 0) != control.RowVersion) throw new PdmConflictException("项目执行状态已更新，请刷新后重新确认。");
            var saved = control with { RowVersion = control.RowVersion + 1 };
            workControls[saved.ProjectId] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task<IReadOnlyList<ProjectWorkControl>> ListPendingWorkControlsAsync(CancellationToken ct)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<ProjectWorkControl>>(workControls.Values
            .Where(control => control.ClosePendingWork || control.PendingNotice is not null).ToArray());
    }

    public Task CompleteWorkControlEffectsAsync(Guid projectId, long rowVersion, CancellationToken ct)
    {
        lock (gate)
        {
            if (workControls.GetValueOrDefault(projectId) is { } current && current.RowVersion == rowVersion)
                workControls[projectId] = current with { ClosePendingWork = false, PendingNotice = null };
            return Task.CompletedTask;
        }
    }

    public Task<ProjectPlan> SavePlanAsync(ProjectPlan plan, long? expectedRowVersion, ProjectPlanVersion? version, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var current = plan.Auxiliary is null
                ? plans.Values.FirstOrDefault(item => item.Auxiliary is null && item.ProjectId == plan.ProjectId)
                : plans.GetValueOrDefault(plan.Id);
            if (current is { IsDeleted: true } && expectedRowVersion is null)
            {
                // Keep the archived history and monotonically increasing revision when a new draft is created.
                plan = plan with { Id = current.Id };
                expectedRowVersion = current.RowVersion;
            }
            else if (current is not null && (current.Id != plan.Id || current.IsDeleted)) throw new PdmConflictException("计划已不存在或已被替换，请刷新后重试。");
            if (current is null && expectedRowVersion is not null) throw new PdmConflictException("计划已不存在，请刷新后重试。");
            if (current is not null && current.RowVersion != expectedRowVersion) throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
            if (version is not null) versions.Add(version with { VersionNumber = versions.Count(item => item.PlanId == plan.Id) + 1 });
            var saved = plan with { RowVersion = (current?.RowVersion ?? 0) + 1 };
            plans[saved.Id] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task<IReadOnlyList<ProjectPlanVersion>> ListVersionsAsync(Guid planId, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<ProjectPlanVersion>>(versions.Where(item => item.PlanId == planId).OrderByDescending(item => item.VersionNumber).ToArray());
    }

    public Task DeletePlansAsync(IReadOnlyDictionary<Guid, long> expectedRowVersions, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var selected = expectedRowVersions.Select(item => plans.Values.FirstOrDefault(plan => plan.Auxiliary is null && plan.ProjectId == item.Key) is { } plan
                ? (Plan: plan, Expected: item.Value)
                : throw new PdmConflictException("计划已不存在，请刷新后重试。")).ToArray();
            if (selected.Any(item => item.Plan.RowVersion != item.Expected))
                throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
            foreach (var item in selected)
            {
                plans.Remove(item.Plan.Id);
                versions.RemoveAll(version => version.PlanId == item.Plan.Id);
            }
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<ProjectPlan>> SavePlansAsync(IReadOnlyList<ProjectPlanWrite> writes, CancellationToken cancellationToken,
        ProjectPlanReadGuard? readGuard = null)
    {
        lock (gate)
        {
            if (readGuard is not null && (!plans.TryGetValue(readGuard.PlanId, out var checkedPlan)
                || checkedPlan.IsDeleted || checkedPlan.RowVersion != readGuard.RowVersion || checkedPlan.ProjectId != readGuard.ProjectId))
                throw new PdmConflictException("主项目计划已更新，请刷新后重新比对。");
            var originalPlans = plans.ToArray();
            var originalVersionCount = versions.Count;
            try
            {
                var saved = writes.Select(write =>
                {
                    try { return SavePlanAsync(write.Plan, write.ExpectedRowVersion, write.Version, cancellationToken).GetAwaiter().GetResult(); }
                    catch (PdmConflictException) when (readGuard is not null)
                    {
                        throw new PdmConflictException($"子项目 {write.ProjectCode} 的计划在保存时已更新，本批未保存，请刷新后重试。");
                    }
                }).ToArray();
                cancellationToken.ThrowIfCancellationRequested();
                var notifications = writes.SelectMany(write => write.Notifications ?? []).ToArray();
                if (notifications.Length > 0)
                    (notificationsRepository ?? throw new InvalidOperationException("未配置计划通知存储。")).InsertFilteredUserNotifications(notifications);
                return Task.FromResult<IReadOnlyList<ProjectPlan>>(saved);
            }
            catch
            {
                plans.Clear();
                foreach (var item in originalPlans) plans.Add(item.Key, item.Value);
                versions.RemoveRange(originalVersionCount, versions.Count - originalVersionCount);
                throw;
            }
        }
    }
}
