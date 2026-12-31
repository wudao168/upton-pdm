using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProjectMemberTodo(Guid Id, Guid ProjectId, string ProjectCode, string ProjectName,
    string Source, string Title, string Status, DateOnly? DueDate = null);

public sealed record ProjectMemberWorkloadRow(string MemberId, string Name, int Count, bool CanViewDetails,
    IReadOnlyList<ProjectMemberTodo> Todos);

public sealed class ProjectMemberWorkload(IPdmRepository repository, IProjectPlanningRepository planning, IProjectOplRepository opl)
{
    public async Task<IReadOnlyList<ProjectMemberWorkloadRow>> ReadAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var selected = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        if (selected is null || !CanReadOverview(selected))
            throw new UnauthorizedAccessException("当前账号无权查看该项目的成员待办压力。");

        var root = selected.Resource.Root;
        var family = (await repository.ListProjectFamilyHeadersAsync(root.Id, ct))
            .Where(project => project.IsActive && project.OrganizationId == root.OrganizationId)
            .Append(root).Append(selected.Resource.Project).DistinctBy(project => project.Id).ToArray();
        var otherIds = family.Where(project => project.Id != projectId).Select(project => project.Id).ToArray();
        var grants = (await AuthorizationPolicy.ReadProjectGrantsAsync(repository, otherIds, family, actor, ct,
            selected.Resource.Directory)).ToDictionary(pair => pair.Key, pair => pair.Value);
        grants[projectId] = selected;
        var readable = grants.Values.Where(CanReadOverview).ToDictionary(grant => grant.Resource.Project.Id);
        var stopped = await new ProjectWorkGate(planning, repository).ReadAsync(family, ct);

        Guid[] Viewable(string tab, string? permission = null) => readable.Values
            .Where(grant => !stopped.ContainsKey(grant.Resource.Project.Id)
                && grant.Allows(ProjectCenterPermissions.Tab(tab)) && (permission is null || grant.Allows(permission)))
            .Select(grant => grant.Resource.Project.Id).ToArray();
        var planIds = Viewable("project-plan", "project.plan.view");
        var oplIds = Viewable("opl", "project.opl.view").ToHashSet();
        var releaseIds = Viewable("release").Where(id => readable[id].Allows("release.view")
            || readable[id].Allows(ElectricalReleasePermissions.View)).ToArray();
        var recordIds = Viewable("records");
        var plansTask = planIds.Length == 0 ? Task.FromResult<IReadOnlyList<ProjectPlan>>([]) : planning.ListPlansAsync(planIds, ct);
        var auxiliaryTask = planning.ListAuxiliaryPlansAsync(planIds, ct);
        var oplTask = oplIds.Count == 0 || !grants.TryGetValue(root.Id, out var rootGrant) || !rootGrant.Allows(PermissionCodes.ProjectContentView)
            ? Task.FromResult<IReadOnlyList<OplIssue>>([]) : opl.ListAsync(root.Id, ct);
        var approvalsTask = repository.ListPendingApprovalTasksByProjectAsync(releaseIds, ct);
        var recordsTask = repository.ListPendingProjectRecordTodosAsync(recordIds, ct);
        await Task.WhenAll(plansTask, auxiliaryTask, oplTask, approvalsTask, recordsTask);

        var names = selected.Resource.Directory.Users.ToDictionary(user => user.Username, user => user.DisplayName, StringComparer.OrdinalIgnoreCase);
        var members = new Dictionary<string, List<ProjectMemberTodo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in readable.Values.Select(grant => grant.Resource.Project))
        {
            var participants = project.ResponsibleUsers.Concat(project.Designers).Concat(project.DesignLeads)
                .Concat(project.CollaborativeProjectManagers).Concat(project.PhaseOwners.Values)
                .Concat(project.CustomPositionMembers.Values.SelectMany(users => users))
                .Concat([project.PrimaryProjectManager ?? "", project.DesignLead ?? "", project.Owner]);
            foreach (var member in participants.SelectMany(MemberNames))
                members.TryAdd(member, []);
        }

        void Add(Guid target, Guid id, string? assignees, string source, string title, string status, DateOnly? due = null)
        {
            if (stopped.ContainsKey(target) || !readable.TryGetValue(target, out var grant)) return;
            var project = grant.Resource.Project;
            foreach (var member in MemberNames(assignees))
            {
                if (!members.TryGetValue(member, out var items)) members[member] = items = [];
                items.Add(new(id, target, project.Code, project.Name, source, title, status, due));
            }
        }

        var plans = (await plansTask).Concat(await auxiliaryTask).Where(plan => !plan.IsDeleted).Select(plan => plan.ChangeDraftSource ?? plan)
            .Where(plan => plan.ApprovalStatus == ProjectPlanApprovalStatus.Approved).ToArray();
        var delegated = plans.SelectMany(plan => plan.Tasks)
            .Where(task => task.SourceTaskId.HasValue).Select(task => task.SourceTaskId!.Value).ToHashSet();
        foreach (var plan in plans)
            foreach (var task in plan.Tasks.Where(task => task.Status != ProjectPlanTaskStatus.Completed && !delegated.Contains(task.Id)))
                Add(plan.ProjectId, task.Id, task.Assignee, "项目计划", plan.Auxiliary is null ? task.Name : $"{plan.Auxiliary.Name} · {task.Name}",
                    task.Status == ProjectPlanTaskStatus.InProgress ? "进行中" : "未开始", task.PlannedFinish);

        foreach (var issue in await oplTask)
        {
            var target = issue.RelatedProjectId ?? issue.ProjectId;
            if (oplIds.Contains(target) && ProjectOplService.Open(issue))
                Add(target, issue.Id, issue.Owner, "OPL", issue.Description, issue.Status, issue.DueDate);
        }

        var approvals = await approvalsTask;
        foreach (var group in approvals)
        {
            var grant = readable[group.Key];
            foreach (var task in group.Where(task => grant.Allows("release.view") || task.ElectricalApproval))
            {
                var assignees = task.Participants?.Remaining() ?? [task.Assignee];
                foreach (var assignee in assignees)
                    Add(group.Key, task.Id, assignee, "发布审批", task.ReleasePackageNumber,
                        task.PackageState == ReleasePackageState.ProcessReview ? "待工艺审核" : "待审批");
            }
        }

        foreach (var task in await recordsTask)
            if (task.ProjectId is Guid target)
                Add(target, task.Id, task.Recipient, "项目记录", task.Content, "待处理", task.DueDate);

        var mayViewOtherTodos = readable.Values.Where(grant => grant.Allows(FunctionPermissionCatalog.ProjectMemberTodoView))
            .Select(grant => grant.Resource.Project.Id).ToHashSet();
        return members.Select(pair =>
        {
            var items = pair.Value.DistinctBy(todo => (todo.Source, todo.Id)).ToArray();
            var own = string.Equals(pair.Key, actor, StringComparison.OrdinalIgnoreCase);
            var details = items.Where(todo => own || mayViewOtherTodos.Contains(todo.ProjectId))
                .OrderBy(todo => todo.DueDate ?? DateOnly.MaxValue).ThenBy(todo => todo.ProjectCode, StringComparer.Ordinal).ToArray();
            var name = names.GetValueOrDefault(pair.Key)?.Trim();
            return new ProjectMemberWorkloadRow(pair.Key, string.IsNullOrEmpty(name) || string.Equals(name, pair.Key, StringComparison.OrdinalIgnoreCase)
                ? "姓名待补充" : name, items.Length, own || details.Length > 0 || selected.Allows(FunctionPermissionCatalog.ProjectMemberTodoView), details);
        }).OrderByDescending(member => member.Count).ThenBy(member => member.Name, StringComparer.Ordinal)
            .ThenBy(member => member.MemberId, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool CanReadOverview(AuthorizationPolicy.ProjectGrantSnapshot grant) => grant.Allows(PermissionCodes.ProjectView)
        && grant.Allows(PermissionCodes.ProjectContentView) && grant.Allows(ProjectCenterPermissions.Tab("overview"));

    private static IEnumerable<string> MemberNames(string? value) => (value ?? string.Empty)
        .Split(['、', ',', '，', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase);
}
