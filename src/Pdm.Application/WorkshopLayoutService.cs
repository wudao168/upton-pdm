using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class WorkshopLayoutService(IPdmRepository repository, IWorkshopStore store, TimeProvider clock)
{
    private static CurrentTenant RequireView()
    {
        var tenant = TenantContext.Current;
        if (tenant is null || tenant.CompanyId == Guid.Empty || !tenant.HasPermission(WorkshopPermissions.View))
            throw new UnauthorizedAccessException("没有查看当前公司装配场地的权限。");
        return tenant;
    }

    private static void RequireManagement(CurrentTenant tenant)
    {
        if (!tenant.HasPermission(WorkshopPermissions.Manage))
            throw new UnauthorizedAccessException("没有管理车间布局和设施的权限。");
    }

    private async Task<Project> RequireAssignmentAsync(CurrentTenant tenant, Guid projectId, CancellationToken ct)
    {
        var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, tenant.Username, ct);
        if (grant is null || grant.Resource.Project.OrganizationId != tenant.CompanyId ||
            !grant.Allows(PermissionCodes.ProjectView) || !grant.Allows(WorkshopPermissions.Assign))
            throw new UnauthorizedAccessException("没有为该项目分配或释放装配场地的权限，请核对公司和项目授权范围。");
        return grant.Resource.Project;
    }

    private static string Name(string? name) => string.IsNullOrWhiteSpace(name) ? "姓名待补充" : name.Trim();
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    private async Task<Dictionary<Guid, WorkshopProject>> ProjectsAsync(CurrentTenant tenant, CancellationToken ct)
    {
        if (!tenant.HasPermission(PermissionCodes.ProjectView)) return [];
        var headers = await repository.ListProjectHeadersAsync(ct);
        var ids = headers.Where(p => p.OrganizationId == tenant.CompanyId).Select(p => p.Id).ToArray();
        if (ids.Length == 0) return [];
        var directory = await repository.GetOrganizationDirectoryAsync(ct);
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, ids, headers, tenant.Username, ct, directory);
        var names = directory.Users.ToDictionary(user => user.Username, user => user.DisplayName, StringComparer.OrdinalIgnoreCase);
        string? PhaseNames(Project root, string phase)
        {
            if (!root.PhaseOwners.TryGetValue(phase, out var value) || string.IsNullOrWhiteSpace(value)) return null;
            var people = value.Split('、', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(account => Name(names.GetValueOrDefault(account)));
            var result = string.Join('、', people);
            return result.Length == 0 ? null : result;
        }
        // Resolve a main project's phase owners once, never from child assignments or account roles.
        var assembly = grants.Values.Where(g => g.Resource.Project.ParentProjectId is null && g.Allows(PermissionCodes.ProjectView))
            .Select(g => g.Resource.Project).ToDictionary(p => p.Id, p => (Mechanical: PhaseNames(p, "MechanicalAssembly"),
                Electrical: PhaseNames(p, "ElectricalAssembly")));
        var projects = new Dictionary<Guid, WorkshopProject>();
        foreach (var (id, grant) in grants)
        {
            if (!grant.Allows(PermissionCodes.ProjectView)) continue;
            var p = grant.Resource.Project;
            // Child headers may contain inherited data. Only a separate grant on the root
            // authorizes exposing its identity, customer, unit, delivery or manager.
            var root = grants.TryGetValue(grant.Resource.Root.Id, out var parent) && parent.Allows(PermissionCodes.ProjectView)
                ? parent.Resource.Project : null;
            var manager = root is null ? p.DirectStaffing?.PrimaryManager : p.PrimaryProjectManager ?? root.PrimaryProjectManager;
            var owners = root is null ? default : assembly.GetValueOrDefault(root.Id);
            projects[id] = new(id, p.Code, p.Name, Name(names.GetValueOrDefault(manager ?? "")), root?.DeliveryDate,
                grant.Allows(WorkshopPermissions.Assign), root?.Id, p.ParentProjectId.HasValue, root?.CustomerName, root?.ExecutionUnitName,
                owners.Mechanical, owners.Electrical);
        }
        return projects;
    }

    public async Task<WorkshopLayoutView> ReadAsync(DateOnly? date, CancellationToken ct)
    {
        var tenant = RequireView();
        var today = Today;
        var day = date ?? today;
        var snapshot = await store.LatestAsync(tenant.CompanyId, day < today ? day : null, ct) ?? WorkshopRevision.Empty();
        var projects = await ProjectsAsync(tenant, ct);
        var visible = new List<WorkshopAllocation>();
        var masked = new List<string>();
        var reserved = new List<string>();
        foreach (var a in snapshot.Allocations)
        {
            if (a.StartDate > day)
            {
                reserved.AddRange(a.Cells);
                continue;
            }
            if (a.ProjectId is Guid id && projects.ContainsKey(id)) visible.Add(a);
            else masked.AddRange(a.Cells);
        }
        // Return one unlabelled area: neither the number of private projects nor their dates, colors or remarks are exposed.
        if (masked.Count > 0)
            visible.Add(new(Guid.Empty, null, masked.Order(StringComparer.Ordinal).ToArray(), "#9399a4", day, null, ""));
        var change = snapshot.Change;
        var canManage = tenant.HasPermission(WorkshopPermissions.Manage);
        var canUndo = day >= today && CanUndo(snapshot, tenant) &&
            (change.ProjectId is Guid pid ? projects.GetValueOrDefault(pid)?.CanAssign == true : canManage);
        IReadOnlyList<WorkshopHistory> history = change.Version > 0
            ? await store.HistoryAsync(tenant.CompanyId, change.Version, ct) : [];
        return new(change.Version, snapshot.Plan, projects.Values.ToArray(), visible.ToArray(),
            history.Where(h => h.ProjectId is not Guid id || projects.ContainsKey(id)).ToArray(),
            canManage, projects.Values.Any(p => p.CanAssign), canUndo, today, reserved.Order(StringComparer.Ordinal).ToArray());
    }

    private static PdmConflictException Conflict() => new("场地版本已变更，请刷新后核对最新的分配和设施。");

    private async Task<WorkshopRevision> CurrentAsync(CurrentTenant tenant, long version, CancellationToken ct)
    {
        var current = await store.LatestAsync(tenant.CompanyId, null, ct) ?? WorkshopRevision.Empty();
        if (version != current.Change.Version) throw Conflict();
        return current;
    }

    private async Task<WorkshopVersion> CommitAsync(CurrentTenant tenant, WorkshopRevision updated, string action,
        Project? project, string[] cells, string[] before, CancellationToken ct)
    {
        var version = updated.Change.Version + 1;
        var now = clock.GetLocalNow();
        var next = updated with
        {
            ActorId = tenant.UserId, BusinessDate = DateOnly.FromDateTime(now.DateTime),
            Change = new(version, action, project?.Id, project?.Name, cells.Length, cells, before,
                now.ToUniversalTime(), Name(tenant.UserDisplayName))
        };
        if (!await store.AppendAsync(tenant.CompanyId, next, ct)) throw Conflict();
        return new(version);
    }

    public async Task<WorkshopVersion> SavePlanAsync(WorkshopPlanInput input, CancellationToken ct)
    {
        var tenant = RequireView();
        RequireManagement(tenant);
        var current = await CurrentAsync(tenant, input.Version, ct);
        // 旧客户端提交的布局没有注释字段。只有明确提交空列表才会删除全部注释。
        if (input.Plan is { Annotations: null } && current.Plan.Annotations is { Length: > 0 } existing)
            input = input with { Plan = input.Plan with { Annotations = existing } };
        var grid = new WorkshopGrid(input.Plan);
        if (current.Allocations.Length > 0 &&
            (current.Plan.CellWidth != input.Plan.CellWidth || current.Plan.CellHeight != input.Plan.CellHeight))
            throw new PdmRuleException("仍有项目占用或预约。请先核对并释放相关场地，再修改单元格尺寸。");
        grid.CheckCells(current.Allocations.SelectMany(a => a.Cells));
        return await CommitAsync(tenant, current with { Plan = input.Plan }, "调整布局", null, [], [], ct);
    }

    private static string[] Selected(string[]? input)
    {
        if (input is not { Length: > 0 } || input.Any(string.IsNullOrWhiteSpace))
            throw new PdmRuleException("请先选择要操作的场地。");
        return input.Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task<WorkshopVersion> AllocateAsync(WorkshopAllocationInput input, CancellationToken ct)
    {
        var tenant = RequireView();
        var project = await RequireAssignmentAsync(tenant, input.ProjectId, ct);
        if (!project.IsActive) throw new PdmRuleException("项目已停用，无法新增场地分配。");
        var current = await CurrentAsync(tenant, input.Version, ct);
        var cells = Selected(input.Cells);
        var before = input.ReplaceCells is { Length: > 0 } ? Selected(input.ReplaceCells) : [];
        if (project.ParentProjectId.HasValue && cells.Length > before.Length)
            throw new PdmRuleException("请使用主项目分配场地。原有子项目占用可移动或释放，不能新增或扩大。");
        var remove = before.ToHashSet(StringComparer.Ordinal);
        var owners = current.Allocations.SelectMany(a => a.Cells.Select(cell => (cell, a))).ToDictionary(t => t.cell, t => t.a);
        if (before.Any(cell => owners.GetValueOrDefault(cell)?.ProjectId != project.Id))
            throw new PdmConflictException("原选区已变化或不属于该项目，请刷新后重新选择。");
        var grid = new WorkshopGrid(current.Plan);
        grid.CheckCells(cells);
        // Expected release is an advisory date, never permission to overwrite a late project or a reservation.
        if (cells.Any(cell => !remove.Contains(cell) && owners.ContainsKey(cell)))
            throw new PdmConflictException("选区内已有项目占用或预约，请先释放或更换场地。");

        var allocations = current.Allocations.ToList();
        if (before.Length == 0)
        {
            if (input.StartDate < Today || input.ExpectedReleaseDate < input.StartDate)
                throw new PdmRuleException("计划进场日期不能早于今天，预计释放日期不能早于进场日期。");
            if (!WorkshopGrid.ValidColor(input.Color)) throw new PdmRuleException("请重新选择项目颜色。");
            var remark = input.Remark?.Trim() ?? "";
            if (remark.Length > 1000) throw new PdmRuleException("分配备注不能超过 1000 个字符。");
            allocations.Add(new(Guid.NewGuid(), project.Id, cells, input.Color, input.StartDate, input.ExpectedReleaseDate, remark));
            // The project color is global within this company's board, including disconnected areas.
            allocations = allocations.Select(a => a.ProjectId == project.Id ? a with { Color = input.Color } : a).ToList();
        }
        else if (grid.Translation(before, cells) is { } translation)
        {
            allocations = allocations.Select(a => a.ProjectId == project.Id
                ? a with { Cells = a.Cells.Select(cell => translation.GetValueOrDefault(cell, cell)).ToArray() }
                : a).ToList();
        }
        else
        {
            // Preserve the dates and remarks of each source when an occupied area changes shape.
            var additions = new Dictionary<Guid, List<string>>();
            var target = cells.ToHashSet(StringComparer.Ordinal);
            var sources = before.Where(cell => !target.Contains(cell)).Select(cell => owners[cell]).ToArray();
            var offset = 0;
            foreach (var cell in cells)
            {
                if (remove.Contains(cell)) continue;
                var source = offset < sources.Length ? sources[offset++] : owners[before[0]];
                if (!additions.TryGetValue(source.Id, out var added)) additions[source.Id] = added = [];
                added.Add(cell);
            }
            allocations = allocations.Select(a => a.ProjectId == project.Id
                ? a with { Cells = a.Cells.Where(cell => !remove.Contains(cell) || target.Contains(cell))
                    .Concat(additions.GetValueOrDefault(a.Id) ?? []).ToArray() }
                : a).Where(a => a.Cells.Length > 0).ToList();
        }
        return await CommitAsync(tenant, current with { Allocations = allocations.ToArray() },
            before.Length == 0 ? "分配场地" : "调整范围", project, cells, before, ct);
    }

    public async Task<WorkshopVersion> ReleaseAsync(WorkshopReleaseInput input, CancellationToken ct)
    {
        var tenant = RequireView();
        var project = await RequireAssignmentAsync(tenant, input.ProjectId, ct);
        var current = await CurrentAsync(tenant, input.Version, ct);
        var day = input.Date ?? Today;
        if (day < Today) throw new PdmRuleException("历史布局仅供查看，请切换到今天或预约日期。");
        var eligible = current.Allocations.Where(a => a.ProjectId == project.Id && a.StartDate <= day)
            .SelectMany(a => a.Cells).ToHashSet(StringComparer.Ordinal);
        var cells = input.All ? eligible.ToArray() : Selected(input.Cells);
        if (cells.Length == 0 || cells.Any(cell => !eligible.Contains(cell)))
            throw new PdmConflictException("选区已变化或包含不属于当前项目的格子，请刷新后再释放。");
        var released = cells.ToHashSet(StringComparer.Ordinal);
        var updated = current.Allocations.Select(a => a.ProjectId == project.Id
            ? a with { Cells = a.Cells.Where(cell => !released.Contains(cell)).ToArray() } : a)
            .Where(a => a.Cells.Length > 0).ToArray();
        return await CommitAsync(tenant, current with { Allocations = updated },
            input.All ? "全部释放" : "部分释放", project, cells, [], ct);
    }

    private static bool CanUndo(WorkshopRevision current, CurrentTenant tenant) =>
        current.Change.Version > 0 && current.ActorId == tenant.UserId && !current.Change.Action.StartsWith("撤销", StringComparison.Ordinal);

    public async Task<WorkshopVersion> UndoAsync(WorkshopVersion input, CancellationToken ct)
    {
        var tenant = RequireView();
        var current = await CurrentAsync(tenant, input.Version, ct);
        if (!CanUndo(current, tenant)) throw new UnauthorizedAccessException("仅可撤销本人最近一次尚未撤销的场地操作。");
        Project? project = null;
        if (current.Change.ProjectId is Guid id) project = await RequireAssignmentAsync(tenant, id, ct);
        else RequireManagement(tenant);
        var previous = input.Version == 1 ? WorkshopRevision.Empty()
            : await store.PreviousAsync(tenant.CompanyId, input.Version, ct) ?? throw Conflict();
        return await CommitAsync(tenant, current with { Plan = previous.Plan, Allocations = previous.Allocations },
            "撤销" + current.Change.Action, project, current.Change.Cells, current.Change.PreviousCells, ct);
    }
}
