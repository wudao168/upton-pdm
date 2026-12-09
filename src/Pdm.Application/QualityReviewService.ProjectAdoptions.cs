using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class QualityReviewService
{
    private const int MaximumAdoptionsPerRequest = 50;

    private async Task<bool> CanAddAdoptionsAsync(Project project, string actor, UserRole role, CancellationToken ct)
    {
        if (validationPlans is null || !project.IsActive || Root(project) != project.Id) return false;
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ValidationPlanEdit, ct)) return false;
        var context = await AuthorizationPolicy.CreateContextAsync(repository, project.Id, actor, ct);
        if (context is null) return false;
        var settings = await repository.GetAuthorizationSettingsAsync(ct);
        return AuthorizationPolicy.GlobalAllows(settings, context.User, project.OrganizationId, QualityReviewPermissions.Experience)
            && AuthorizationPolicy.Decide(settings, context, ProjectCenterPermissions.Write).Allowed;
    }

    private async Task<Project> RequireAdoptionProjectAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var project = await RequireProjectAsync(projectId, actor, QualityReviewPermissions.SummaryView, ct);
        if (Root(project) != projectId || !project.IsActive)
            throw new PdmRuleException("请选择当前公司的有效主项目来新增经验采用。");
        if (!await CanAddAdoptionsAsync(project, actor, role, ct))
            throw new UnauthorizedAccessException("新增经验采用需要公司经验管理权限和当前项目的验证计划编辑权限。");
        return project;
    }

    public async Task<ProjectExperienceCandidates> ProjectExperienceCandidatesAsync(Guid projectId, string actor,
        UserRole role, CancellationToken ct)
    {
        var project = await RequireAdoptionProjectAsync(projectId, actor, role, ct);
        var catalog = await store.ReadAsync(project.OrganizationId!.Value, ct);
        var plan = await validationPlans!.FindPlanAsync(project.Id, ct);
        var adopted = catalog.Adoptions.Where(item => item.ProjectId == projectId).Select(item => item.ExperienceId).ToHashSet();
        var experiences = catalog.Experiences.Where(item => !adopted.Contains(item.Id))
            .OrderByDescending(item => item.PublishedAt).ToArray();
        if (experiences.Length == 0) return new(catalog.RowVersion, [], plan?.State);

        var themes = catalog.Themes.ToDictionary(theme => theme.Id);
        var improvements = catalog.Improvements.ToDictionary(improvement => improvement.Id);
        var sourceIds = experiences.SelectMany(experience => ExperienceSourceIds(experience,
            improvements.GetValueOrDefault(experience.ImprovementId))).ToHashSet();
        var sourceCodes = new Dictionary<Guid, string>();
        if (sourceIds.Count > 0)
        {
            foreach (var source in (await ProjectsAsync(catalog.CompanyId, ct)).Where(item => sourceIds.Contains(item.Id)))
            {
                if (await repository.HasProjectContentReadAccessAsync(source.Id, actor, role, ct))
                    sourceCodes[source.Id] = source.Code;
            }
        }

        var candidates = experiences.Select(experience =>
        {
            var improvement = improvements.GetValueOrDefault(experience.ImprovementId);
            var category = improvement is null ? null : themes.GetValueOrDefault(improvement.ThemeId)?.Name;
            var codes = ExperienceSourceIds(experience, improvement).Where(sourceCodes.ContainsKey)
                .Select(id => sourceCodes[id]).Distinct().Order().ToArray();
            return new ProjectExperienceCandidate(experience.Id, experience.Title, experience.Content, experience.Applicability,
                category ?? "未分类", codes, experience.Revision, experience.PublishedAt);
        }).ToArray();
        return new(catalog.RowVersion, candidates, plan?.State);
    }

    private static IEnumerable<Guid> ExperienceSourceIds(QualityExperience experience, QualityImprovement? improvement) =>
        improvement is null ? [] : improvement.Observations.Concat(improvement.PreviousCycles.SelectMany(cycle => cycle.Observations))
            .Where(observation => observation.RecordedAt <= experience.PublishedAt).Select(observation => observation.ProjectId);

    public async Task<ProjectExperienceAdoptionResult> AddProjectExperienceAdoptionsAsync(Guid projectId,
        AddProjectExperienceAdoptions input, string actor, UserRole role, CancellationToken ct)
    {
        var project = await RequireAdoptionProjectAsync(projectId, actor, role, ct);
        var ids = input.ExperienceIds?.Distinct().ToArray() ?? [];
        if (ids.Length is 0 or > MaximumAdoptionsPerRequest || ids.Contains(Guid.Empty))
            throw new PdmRuleException($"请选择1至{MaximumAdoptionsPerRequest}条已发布经验。");
        if (input.DueOn < Today) throw new PdmRuleException("完成日期须为今天或以后。");

        var companyId = project.OrganizationId!.Value;
        var owner = await PersonAsync(input.Owner, companyId, ct);
        if (!await ProjectCanAsync(projectId, owner, QualityReviewPermissions.AdoptionConfirm, ct))
            throw new PdmRuleException("所选负责人没有该项目的经验采用确认权限。");
        var catalog = await store.ReadAsync(companyId, ct);
        var requested = ids.ToHashSet();
        var existing = catalog.Adoptions.Where(item => item.ProjectId == projectId && requested.Contains(item.ExperienceId)).ToArray();
        if (existing.Length == ids.Length && existing.All(item => item.ValidationPlanRevision.HasValue
            && Same(item.Owner, owner) && item.DueOn == input.DueOn))
            return new(existing.Length, existing.Max(item => item.ValidationPlanRevision!.Value));
        if (existing.Length > 0 || catalog.RowVersion != input.ExpectedRowVersion)
            throw new PdmConflictException("经验列表已变化，请重新打开新增经验后再选择。");
        var experiences = catalog.Experiences.Where(item => requested.Contains(item.Id)).ToDictionary(item => item.Id);
        if (experiences.Count != ids.Length) throw new PdmNotFoundException("所选经验不存在，请刷新后重试。");

        var previous = await validationPlans!.FindPlanAsync(projectId, ct);
        if (previous?.State == ProjectValidationPlanState.PendingApproval)
            throw new PdmConflictException("验证计划正在审批，请等待审批完成，或按流程撤回后再新增经验。");
        if (previous?.State == ProjectValidationPlanState.Superseded)
            throw new PdmConflictException("当前验证计划版本已失效，请核对版本后重试。");
        if ((previous?.Items.Count ?? 0) + ids.Length > 500)
            throw new PdmRuleException("本次采用会超出验证计划500条检查项的上限，请减少选择。");

        var now = clock.GetUtcNow();
        var draft = previous is { State: ProjectValidationPlanState.Draft or ProjectValidationPlanState.Rejected }
            ? previous with { UpdatedBy = actor, UpdatedAt = now, RowVersion = previous.RowVersion + 1 }
            : ValidationPlanService.NewDraft(projectId, previous, actor, now);
        var adoptions = ids.Select(id => new QualityAdoption(Guid.NewGuid(), id, projectId, owner, input.DueOn, "待检查", "")
            { ValidationPlanRevision = draft.RevisionNumber }).ToArray();
        int sortOrder = draft.Items.Select(item => item.SortOrder).DefaultIfEmpty().Max();
        var ownerName = Name((await repository.FindUserAsync(owner, ct))?.DisplayName);
        var items = adoptions.Select(adoption =>
        {
            var experience = experiences[adoption.ExperienceId];
            var content = $"{experience.Title}：{experience.Content}";
            if (content.Length > 1500) content = content[..1499] + "…";
            return new ProjectValidationPlanItem(Guid.NewGuid(), null, null, "经验采用", content, "经验采用",
                input.DueOn, null, null, ownerName, null, ++sortOrder) { SourceAdoptionId = adoption.Id };
        }).ToArray();

        var next = catalog with { Adoptions = [.. catalog.Adoptions, .. adoptions] };
        if (!await store.SaveWithPlanAsync(next, previous, draft with { Items = [.. draft.Items, .. items] }, ct))
            throw new PdmConflictException("经验列表已变化，请重新打开新增经验后再选择。");
        await repository.AppendAuditAsync(new(Guid.NewGuid(), now, actor, "quality.experience.adopt", "QualityReview",
            projectId.ToString(), $"采用{items.Length}条经验并加入验证计划R{draft.RevisionNumber}"), ct);
        return new(items.Length, draft.RevisionNumber);
    }
}
