using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

// 本人待办是一条短期的单据授权。列表不返回业务内容，打开和签批都从当前单据重新核验。
internal static class AssignedApprovalEndpoints
{
    internal sealed record Answer(bool? Approve, long Version, string? Comment, string[]? Checklist = null);
    private sealed record Sheet(string Title, string Step, long Version, string? Note, string[] Columns, string?[][] Rows, IReadOnlyList<string>? Checklist = null, object? Release = null);
    private static UnauthorizedAccessException Denied() => new("该节点已结束或未分配给你，请刷新待办。");

    internal static ReleaseSetSelection? ApprovalSelection(ReleasePackage package, IEnumerable<BomItem> lines)
    {
        if (package.SetSelection is not { } selection) return null;
        var visible = lines.Select(item => item.Id).ToHashSet();
        return selection with
        {
            DemandQuantities = selection.DemandQuantities?.Where(entry => visible.Contains(entry.Key)).ToDictionary(),
            Configuration = selection.Configuration is { } configuration ? configuration with
            {
                Items = configuration.Items.Where(item => visible.Contains(item.BomItemId)).ToArray(),
                Rows = configuration.Rows.Where(row => row.SourceBomItemIds.All(visible.Contains)).ToArray()
            } : null
        };
    }

    // Only the frozen lines and workflow for this task are visible in the assigned release view.
    internal static object BomApprovalRelease(ReleasePackage package, ApprovalTask current, IEnumerable<BomItem> lines)
    {
        var rows = lines.ToLookup(row => row.Kind);
        IEnumerable<object> For(BomKind kind) => rows[kind].Select(i => new
        {
            i.Id, i.ProjectId, i.Kind, i.Sequence, i.DrawingNumber, i.Name, i.Material, i.Specification,
            i.Brand, i.Quantity, i.Unit, i.Revision, i.Remark, i.IsComplete, i.Weight, i.SurfaceTreatment, i.HeatTreatment
        });
        return new
        {
            package.Id, package.Number, package.State, package.Scope, package.CreatedAt,
            package.ChangeNumber, package.ChangeReason, package.WholeSetMultiplier, package.DrawingPriority, package.DrawingRequiredOn,
            package.WorkflowCode, package.WorkflowVersion, package.PlannedOutsidePurchase, package.StandardBomRevision, package.NonStandardBomRevision, package.ElectricalBomRevision,
            package.SelectedBomItemIds, package.ConfirmedRemovedBomItemIds, SetSelection = ApprovalSelection(package, lines),
            StandardBomSnapshot = For(BomKind.Standard), NonStandardBomSnapshot = For(BomKind.NonStandard), ElectricalBomSnapshot = For(BomKind.Electrical),
            ApprovalTasks = package.ApprovalTasks.Select(step => new
            {
                step.Id, step.Stage, step.Assignee, step.StepName, step.StepOrder, step.Decision, step.DecidedAt,
                step.DecisionBy, step.Comment, step.IsEmergencySubstitute, step.IsSubmitterSkipped,
                Participants = step.Id == current.Id ? step.Participants : null
            })
        };
    }

    internal static void MapAssignedApprovals(this RouteGroupBuilder api)
    {
        const string route = "/assigned-approvals/{kind}/{recordId:guid}/{stepId:guid}";
        api.MapGet(route, (string kind, Guid recordId, Guid stepId, HttpContext http, IPdmRepository repository, CancellationToken ct)
            => Handle(kind, recordId, stepId, null, http, repository, ct));
        api.MapPost(route + "/decision", (string kind, Guid recordId, Guid stepId, Answer input, HttpContext http, IPdmRepository repository, CancellationToken ct)
            => Handle(kind, recordId, stepId, input, http, repository, ct));
    }

    internal static async Task AppendAsync(IServiceProvider services, IPdmRepository repository, UserAccount user,
        IReadOnlyList<Project> projects, List<MyApprovalTaskResponse> results, CancellationToken ct)
    {
        // 程序模板有实名审核与公共批准池。这里只处理已明确指派到本人的任务。
        var programs = services.GetRequiredService<IProgramTemplateRepository>();
        var programService = services.GetRequiredService<ProgramTemplateService>();
        foreach (var task in await programs.ListTasksAsync(user.Username, "", false, ct))
        {
            if (task.Assignee is null || await programs.FindRevisionAsync(task.RevisionId, ct) is not { } revision
                || !await programService.IsAssignedAsync(task, revision, user.Username, ct)) continue;
            results.Add(new(task.Id, Guid.Empty, "标准程序", revision.Name, task.RevisionId, "程序模板", ApprovalStage.Approval,
                ReleasePackageState.Approval, task.CreatedAt, true)
            {
                AssignedKind = "program", StepName = task.Stage == ProgramTemplateApprovalStage.Review ? "程序审核" : "程序批准"
            });
        }
        var materialService = services.GetRequiredService<MaterialService>();
        foreach (var item in await services.GetRequiredService<IMaterialRepository>().ListMaterialCodeApplicationsAsync(null, MaterialCodeApplicationStatus.Pending, ct))
            if (item.BomHeaderKind is null && item.ApprovalWorkflow?.Nodes.OrderBy(x => x.Order).FirstOrDefault(x => x.Decision is null) is { } node
                && node.CanSign(user.Username) && await materialService.IsEligibleForMaterialApprovalAsync(item, user, ct))
                results.Add(new(node.Id, Guid.Empty, "", item.ApplicationName ?? item.BomItemName ?? "料品管理", item.Id,
                    "料号申请", ApprovalStage.Approval, ReleasePackageState.Approval, item.RequestedAt, true)
                    { StepName = node.Name, AssignedKind = "material", Submitter = item.RequestedBy });
        if (projects.Count == 0) return;
        var map = projects.ToDictionary(p => p.Id);
        var ids = map.Keys.ToArray();
        var actor = user.Username;
        void Add(Guid projectId, Guid record, Guid step, string kind, string title, string name, DateTimeOffset at, string applicant)
        {
            if (map.TryGetValue(projectId, out var p))
                results.Add(new(step, p.Id, p.Code, p.Name, record, title, ApprovalStage.Approval, ReleasePackageState.Approval, at, true)
                    { StepName = name, AssignedKind = kind, Submitter = applicant });
        }
        var expenses = await services.GetRequiredService<IExpenseRequestRepository>().PendingApprovalsAsync(ids, ct);
        OrganizationDirectory? org = null;
        foreach (var item in expenses)
        {
            if (item.CurrentStep is not { } step || !step.Participants.CanSign(actor) || !map.TryGetValue(item.ProjectId, out var project)) continue;
            if (step.ExecutionUnitId is not null)
            {
                org ??= await repository.GetOrganizationDirectoryAsync(ct);
                if (!map.TryGetValue(project.RootProjectId ?? project.ParentProjectId ?? project.Id, out var root)
                    || !ExpenseRequestService.CanSign(item, new AuthorizationPolicy.Context(user, project, root, org))) continue;
            }
            Add(project.Id, item.Id, step.Id, "expense", "费用申请", step.Name, item.UpdatedAt, item.Applicant);
        }
        foreach (var book in await services.GetRequiredService<IProjectBonusRepository>().PendingApprovalsAsync(ids, ct))
        foreach (var app in book.Applications.Where(x => x.Status == "Pending"))
            if (app.Steps.FirstOrDefault(x => x.Decision is null) is { } step && step.Participants.CanSign(actor))
                Add(book.ProjectId, book.ProjectId, step.Id, "bonus", "项目奖金", step.Name + (app.Phase == "Shipment" ? "（发货）" : "（终验收）"), app.Audit.LastOrDefault()?.At ?? DateTimeOffset.UnixEpoch, app.Applicant);
    }

    internal static async Task<Func<string?, string?>> ResolveNamesAsync(IPdmRepository repository, IEnumerable<string?> actors, CancellationToken ct)
    {
        var accounts = actors.OfType<string>().Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (accounts.Length == 0) return _ => null;
        var names = await repository.ApprovalDisplayNamesAsync(accounts, ct);
        return actor => actor is not null && names.TryGetValue(actor, out var name) && !string.IsNullOrWhiteSpace(name)
            && !string.Equals(name.Trim(), actor, StringComparison.OrdinalIgnoreCase) ? name.Trim() : null;
    }

    internal static async Task<IEnumerable<MyApprovalTaskResponse>> WithInitiatorsAsync(IPdmRepository repository, List<MyApprovalTaskResponse> tasks, CancellationToken ct)
    {
        // 只查已授权的待办。程序模板允许代提交，旧发布包可能没有自检节点。
        var missing = tasks.Where(t => string.IsNullOrWhiteSpace(t.Submitter) && t.AssignedKind is null or "release" or "program")
            .Select(t => t.ReleasePackageId.ToString()).Distinct().ToArray();
        var audit = missing.Length == 0 ? null : await repository.ApprovalSubmittersAsync(missing, ct);
        string? Actor(MyApprovalTaskResponse t) => !string.IsNullOrWhiteSpace(t.Submitter) ? t.Submitter : audit?.GetValueOrDefault(t.ReleasePackageId.ToString());
        var name = await ResolveNamesAsync(repository, tasks.Select(Actor), ct);
        return tasks.OrderBy(t => t.CreatedAt).Select(t => t with { InitiatorName = name(Actor(t)) });
    }

    private static async Task<IResult> Handle(string kind, Guid recordId, Guid stepId, Answer? input, HttpContext http, IPdmRepository repository, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (actor, role) = PdmEndpointExtensions.CurrentUser(http.User);
        var user = await repository.FindUserAsync(actor, ct) ?? throw Denied();
        if (!user.IsActive) throw Denied();
        var services = http.RequestServices;
        T Get<T>() where T : notnull => services.GetRequiredService<T>();
        async Task Check(Guid projectId, long version)
        {
            var project = await repository.FindProjectAsync(projectId, ct);
            if (project is null || !WorkflowApprovalPolicy.Eligible(user, project)) throw Denied();
            if (input is not null && version != input.Version) throw new PdmConflictException("审批单已变化，请重新打开。");
        }
        if (input is { Approve: null }) throw new PdmRuleException("请选择通过或退回。");
        var approve = input?.Approve == true;
        var decision = approve ? ApprovalDecision.Approved : ApprovalDecision.Rejected;
        if (input is not null && !approve && string.IsNullOrWhiteSpace(input.Comment)) throw new PdmRuleException("请填写退回原因。");
        switch (kind)
        {
            case "program":
            {
                var store = Get<IProgramTemplateRepository>();
                var service = Get<ProgramTemplateService>();
                var task = await store.FindTaskAsync(stepId,ct) ?? throw Denied();
                var revision = await store.FindRevisionAsync(recordId,ct) ?? throw Denied();
                if (!await service.IsAssignedAsync(task,revision,actor,ct)) throw Denied();
                if (input is null)
                {
                    var template = await store.FindAsync(revision.TemplateId,ct) ?? throw Denied();
                    var review = task.Stage == ProgramTemplateApprovalStage.Review;
                    return Results.Ok(new Sheet("程序模板",review ? "程序审核" : "程序批准",task.RowVersion,
                        $"{revision.Name} · {revision.VersionLabel}\n{revision.Description}\n{revision.ChangeNote}",
                        ["分类","厂商","平台","软件版本","适用系列","程序包","验证资料"],
                        [[revision.Category,revision.Vendor,revision.Platform,revision.SoftwareVersion,revision.ApplicableSeries,
                            revision.PackageFileName,revision.EvidenceFileName]],review ? await service.GetChecklistAsync(template.AssetType,ct) : []));
                }
                await service.DecideAsync(stepId,new(approve ? ProgramTemplateApprovalDecision.Approved : ProgramTemplateApprovalDecision.Rejected,
                    input.Comment,input.Checklist ?? [],input.Version),actor,role,ct);
                break;
            }
            case "expense":
            {
                var req = await Get<IExpenseRequestRepository>().FindAsync(recordId, ct) ?? throw Denied();
                if (req.CurrentStep is not { } step || step.Id != stepId || !step.Participants.CanSign(actor)) throw Denied();
                await Check(req.ProjectId, req.RowVersion);
                var resource = await AuthorizationPolicy.CreateContextAsync(repository, req.ProjectId, actor, ct);
                if (resource is null || !ExpenseRequestService.CanSign(req, resource)) throw Denied();
                if (input is null)
                {
                    var applicant = await repository.FindUserAsync(req.Applicant, ct);
                    var name = string.IsNullOrWhiteSpace(applicant?.DisplayName) ? "姓名待补充" : applicant.DisplayName;
                    var department = req.Department == "Procurement" ? "采购部" : "供应链";
                    return Results.Ok(new Sheet("费用申请", step.Name, req.RowVersion,
                        $"{name} · {department} · 需求日期 {req.RequiredOn:yyyy-MM-dd} · 合计 {req.TotalAmount:N2} 元\n{req.Reason}",
                        ["名称","料号","规格","品牌","单位","数量","单价（元）","金额（元）","备注"],
                        req.Lines.Select(l => new[]{l.Name,l.MaterialCode,l.Specification,l.Brand,l.Unit,l.Quantity?.ToString(),l.UnitPrice?.ToString(),l.Amount?.ToString("N2"),l.Note}).ToArray()));
                }
                await Get<ExpenseRequestService>().DecideAsync(req.ProjectId, req.Id, new(input.Version, approve, input.Comment), actor, role, ct);
                break;
            }
            case "bonus":
            {
                var book = await Get<IProjectBonusRepository>().FindAsync(recordId, ct) ?? throw Denied();
                var app = book.Applications.SingleOrDefault(x => x.Status == "Pending" && x.Steps.FirstOrDefault(y => y.Decision is null)?.Id == stepId) ?? throw Denied();
                var step = app.Steps.Single(s => s.Id == stepId);
                if (!step.Participants.CanSign(actor)) throw Denied();
                await Check(book.ProjectId, book.RowVersion);
                if (input is null)
                {
                    var users = (await repository.ListUsersAsync(ct)).Where(u => u.CompanyId == user.CompanyId).ToDictionary(u => u.Username,StringComparer.OrdinalIgnoreCase);
                    return Results.Ok(new Sheet("项目奖金", step.Name, book.RowVersion,
                        $"{(app.Phase == "Shipment" ? "发货" : "终验收")} · 项目得分 {app.ProjectScore} · 合计 {app.Awards.Sum(x=>x.Amount):N2} 元\n{app.MilestoneEvidence}",
                        ["姓名","占比","岗位得分","金额（元）"],app.Awards.Select(a => new[]{users.GetValueOrDefault(a.Username)?.DisplayName ?? "姓名待补充",a.Share.ToString(),a.RoleScore.ToString(),a.Amount.ToString("N2")}).ToArray()));
                }
                await Get<ProjectBonusService>().DecideAssignedAsync(recordId, app.Phase, stepId, approve, new(input.Version,input.Comment ?? ""), actor, ct);
                break;
            }
            case "material":
            {
                var item = await Get<IMaterialRepository>().FindMaterialCodeApplicationAsync(recordId,ct) ?? throw Denied();
                var materialService = Get<MaterialService>();
                if (item.BomHeaderKind is not null || item.Status != MaterialCodeApplicationStatus.Pending
                    || item.ApprovalWorkflow?.Nodes.OrderBy(n => n.Order).FirstOrDefault(n => n.Decision is null) is not { } node
                    || node.Id != stepId || !node.CanSign(actor) || !await materialService.IsEligibleForMaterialApprovalAsync(item, user, ct)) throw Denied();
                if (input is not null && item.RowVersion != input.Version) throw new PdmConflictException("审批单已变化，请重新打开。");
                if (input is null) return Results.Ok(new Sheet("料号申请",node.Name,item.RowVersion,item.Remark,
                    ["名称","申请料号","分类","规格","品牌"],[[item.ApplicationName ?? item.BomItemName,item.RequestedMaterialCode,item.CategoryCode,item.Specification,item.Brand]]));
                var result = await materialService.DecideMaterialCodeApplicationAsync(recordId,input.Version,approve,input.Comment,actor,role,ct);
                await Get<MaterialSyncBatchService>().QueueApprovedBomItemAsync(result.Application, result.Task, actor, ct);
                break;
            }
            case "validation":
            case "quality":
            {
                var quality = kind == "quality";
                var store = quality ? services.GetRequiredKeyedService<IValidationPlanRepository>("quality") : Get<IValidationPlanRepository>();
                var task = (await store.ListPendingApprovalTasksAsync(actor,false,ct)).FirstOrDefault(t=>t.Id==stepId && t.PlanId==recordId && t.CanSign(actor)) ?? throw Denied();
                var plan = await store.FindPlanByIdAsync(recordId,ct) ?? throw Denied();
                var current = plan.ApprovalTasks.OrderBy(t=>t.StepOrder).FirstOrDefault(t=>t.Decision is null);
                if (plan.ProjectId!=task.ProjectId || plan.State!=ProjectValidationPlanState.PendingApproval || current?.Id!=task.Id
                    || !(current.Participants?.CanSign(actor) ?? current.Assignee.Equals(actor,StringComparison.OrdinalIgnoreCase))) throw Denied();
                await Check(plan.ProjectId,plan.RowVersion);
                if(input is null) return Results.Ok(new Sheet(quality ? "质量验收" : "验证计划",task.StepName,plan.RowVersion,
                    $"R{plan.RevisionNumber} · {plan.ValidationDate:yyyy-MM-dd}",["分类","内容","标准","结果","备注"],
                    plan.Items.OrderBy(i=>i.SortOrder).Select(i=>new[]{i.CategoryName,i.ValidationContent,i.ValidationStandard,i.Result,i.Remark}).ToArray()));
                var service = quality ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : Get<ValidationPlanService>();
                await service.DecideAsync(stepId,decision,input.Comment,actor,role,ct);
                break;
            }
            case "release":
            {
                var package = await repository.FindReleasePackageByApprovalTaskAsync(stepId,ct) ?? throw Denied();
                if (package.Id!=recordId || ElectricalApprovalPolicy.IsManaged(package)
                    || package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval)
                    || package.ApprovalTasks.OrderBy(t=>t.StepOrder).FirstOrDefault(t=>t.Decision is null) is not { } task
                    || task.Id!=stepId || !(task.Participants?.CanSign(actor) ?? task.Assignee.Equals(actor,StringComparison.OrdinalIgnoreCase))) throw Denied();
                await Check(package.ProjectId, package.RowVersion);
                if(input is null)
                {
                    var ids = package.SelectedBomItemIds.ToHashSet();
                    var lines = package.StandardBomSnapshot.Concat(package.NonStandardBomSnapshot).Concat(package.MechanicalBomSnapshot).Concat(package.ElectricalBomSnapshot)
                        .Where(b => b.ProjectId == package.ProjectId && (ids.Count==0 ? package.ConfirmedRemovedBomItemIds.Count==0 : ids.Contains(b.Id)))
                        .DistinctBy(b=>b.Id).ToArray();
                    return Results.Ok(new Sheet("BOM 发布",task.StepName ?? "审批",package.RowVersion,$"{package.Number} · {package.ChangeReason}",
                        ["图号","名称","规格","材质","品牌","数量","单位","备注"],
                        lines.Select(b=>new[]{b.DrawingNumber,b.Name,b.Specification,b.Material,b.Brand,
                            (package.SetSelection?.DemandQuantities is null ? b.Quantity : package.DemandQuantity(b)).ToString(),b.Unit,b.Remark}).ToArray(),
                        Release: BomApprovalRelease(package, task, lines)));
                }
                var updated=await Get<PdmWorkflowService>().DecideAsync(task.Id,actor,role,decision,input.Comment,ct,publishImmediately:false,assignedDecision:true);
                if(updated.State==ReleasePackageState.Publishing)Get<ReleasePublishingCoordinator>().TryStart("FinalApproval");
                break;
            }
            default: throw Denied();
        }
        return Results.NoContent();
    }
}
