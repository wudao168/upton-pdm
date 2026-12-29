using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectApplicationApiTests
{
    [Fact]
    public async Task BudgetAdditionsPreserveSnapshotsAndRequireOneVersionedAdjustment()
    {
        using var factory = new PdmApiFactory();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.Where(o => o.IsActive).ToArray();
        var company = companies.First().Id;
        const string add = PermissionCodes.ProjectApplicationBudgetAdd, receive = PermissionCodes.ProjectBudgetAdjustmentReceive;
        var addDefinition = Assert.Single(RolePermissionCatalog.Permissions, item => item.Code == add);
        Assert.Equal("company", addDefinition.Scope);
        Assert.Contains(PermissionCodes.ProjectApplicationBudgetView, addDefinition.Dependencies);
        Assert.Contains(addDefinition.Routes, route => route.Method == "POST" && route.Path == "/api/project-applications/{id}/budget-additions");
        Assert.Equal("project", Assert.Single(RolePermissionCatalog.Permissions, item => item.Code == receive).Scope);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.BudgetAdditionDefaultsApplied);
        foreach (var template in settings.Templates)
        {
            var administrator = template.RoleCode == nameof(UserRole.Administrator);
            Assert.Equal(administrator, template.Grants.Any(g => g.Permission == add));
            Assert.Equal(administrator, template.Grants.Any(g => g.Permission == receive));
        }
        HttpClient Client(string name, UserRole role, Guid organization)
        {
            var client = factory.CreateClient();
            Authenticate(client, name, role.ToString());
            client.DefaultRequestHeaders.Add("X-Company-Id", organization.ToString());
            return client;
        }
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "budget-author", "销售助理甲", "unused",
            UserRole.ProductionViewer, true, RoleCode: "SalesAssistant", CompanyId: company), default);
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "budget-planner", "计划管理甲", "unused",
            UserRole.PlanningManager, true, CompanyId: company), default);
        await ApiTestAuthorization.GrantRoleAsync(repository, "SalesAssistant", PermissionCodes.ProjectApplicationBudgetEdit, add);
        await ApiTestAuthorization.GrantRoleAsync(repository, "PlanningManager", PermissionCodes.ProjectBudgetEdit, PermissionCodes.ProjectBudgetReserve,
            AuthorizationActions.FinancialBudgetRead, PermissionCodes.ProjectOriginalBudgetView, AuthorizationActions.BusinessNotifications, receive);
        using var admin = Client("admin", UserRole.Administrator, company);
        using var sales = Client("budget-author", UserRole.ProductionViewer, company);
        using var planner = Client("budget-planner", UserRole.PlanningManager, company);
        using var other = Client("admin", UserRole.Administrator, companies[1].Id);
        const string path = "/api/project-applications";
        var customer = (await sales.GetFromJsonAsync<ProjectApplicationView>(path))!.Customers.First();
        var input = new ProjectApplicationInput(customer.Id, customer.Name, "预算追加验收", null, new(2027, 3, 10),
            "budget-author", [], "", false)
        {
            Products = await SampleProducts(repository, company), Contract = new("HT-001", "交付设备"),
            SettlementLines = [new("设备", "套", 1, 119468)],
            BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = 5000, ["Nonstandard"] = 25000,
                ["Logistics"] = 1327, ["MechanicalDesign"] = 23200 }
        };
        var created = await sales.PostAsJsonAsync(path, ApplicationRequest(input, 0, true));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var application = (await created.Content.ReadFromJsonAsync<ProjectApplication>())!;
        var route = $"{path}/{application.Id}";
        var actions = route + "/budget-additions";
        async Task<HttpResponseMessage> Add(HttpClient client, long version, string category, string amount, Guid? reverse = null)
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent(version.ToString()), "expectedRowVersion" }, { new StringContent(category), "category" },
                { new StringContent(amount), "amount" }, { new StringContent("客户增加配置"), "reason" },
                { new ByteArrayContent([1, 2, 3]), "file", "说明.pdf" }
            };
            if (reverse.HasValue) form.Add(new StringContent(reverse.Value.ToString()), "reversesId");
            return await client.PostAsync(actions, form);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Add(sales, 0, "Standard", "50")).StatusCode);
        var approve = await admin.PostAsJsonAsync(route + "/approve", new ProjectApplicationApprovalInput(application.RowVersion,
            customer.Id, "P", 2, 1, "0301", null, "", input));
        Assert.True(approve.IsSuccessStatusCode, await approve.Content.ReadAsStringAsync());
        var project = (await approve.Content.ReadFromJsonAsync<ProjectApplication>())!.ProjectId!.Value;
        var budgetUrl = $"/api/projects/{project}/budget";
        async Task<ProjectBudgetView> View() => (await planner.GetFromJsonAsync<ProjectBudgetView>(budgetUrl))!;
        async Task<UserNotification[]> Tasks() => (await planner.GetFromJsonAsync<NotificationInboxWithPopups>(
            "/api/notifications/mine?includeWorkItems=true&includePopups=true"))!.Notifications
            .Where(n => n.Category == "BudgetAdjustmentPending" && n.ProjectId == project).ToArray();
        var before = await View();
        Assert.Empty(await Tasks());
        Assert.True((await sales.GetFromJsonAsync<ProjectApplicationDetail>(route))!.BudgetChanges!.CanAdd);
        Assert.False((await Add(other, before.RowVersion, "Standard", "100")).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Add(planner, before.RowVersion, "Standard", "100")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Add(sales, before.RowVersion, "Standard", "0.001")).StatusCode);
        var concurrent = await Task.WhenAll(Add(sales, before.RowVersion, "Standard", "2000"), Add(sales, before.RowVersion, "Standard", "2000"));
        Assert.Single(concurrent, r => r.IsSuccessStatusCode);
        Assert.Single(concurrent, r => r.StatusCode == HttpStatusCode.Conflict);
        var first = await View();
        var second = await Add(sales, first.RowVersion, "Nonstandard", "3000");
        Assert.True(second.IsSuccessStatusCode, await second.Content.ReadAsStringAsync());
        var current = await View();
        Assert.True(current.CanCompleteAdjustment);
        Assert.Equal(54527, current.OriginalBudgetAmount);
        Assert.Equal(5000, current.Rows.Single(r => r.Input.Category == "Standard").BudgetAmount);
        Assert.Equal(5000, current.Additions.Sum(e => e.Amount));
        var notice = Assert.Single(await Tasks());
        Assert.Equal("todo", notice.WorkKind);
        Assert.Contains("59,527", notice.Content);
        var id = current.Additions.First().Id;
        Assert.Equal(new byte[] { 1, 2, 3 }, await sales.GetByteArrayAsync($"{actions}/{id}/file"));
        Assert.Equal(new byte[] { 1, 2, 3 }, await planner.GetByteArrayAsync($"{budgetUrl}/additions/{id}/file"));
        Assert.False((await other.GetAsync($"{actions}/{id}/file")).IsSuccessStatusCode);
        var lines = current.Rows.Select(r => r.Input).ToArray();
        Task<HttpResponseMessage> Handle(decimal standard, Guid through) => planner.PutAsJsonAsync(budgetUrl,
            new SaveProjectBudgetCommand(lines.Select(l => l.Category == "Standard" ? l with { BudgetAmount = standard } : l).ToArray(),
                current.RowVersion, AdjustThroughId: through));
        Assert.Equal(HttpStatusCode.Conflict, (await Handle(7000, id)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Handle(10001, current.Additions.Last().Id)).StatusCode);
        Assert.Single(await Tasks());
        var save = await Handle(7000, current.Additions.Last().Id);
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
        var adjusted = await View();
        Assert.Equal(3000, adjusted.Rows.Single(r => r.Input.Category == "RiskReserve").BudgetAmount);
        Assert.All(adjusted.Additions, e => Assert.Equal("计划管理甲", e.HandledByName));
        Assert.Empty(await Tasks());
        Assert.Equal(HttpStatusCode.OK, (await Add(sales, adjusted.RowVersion, "", "0", id)).StatusCode);
        var reversed = await View();
        Assert.Single(await Tasks());
        Assert.Equal(3000, reversed.Additions.Sum(e => e.Amount));
        Assert.Equal(HttpStatusCode.Conflict, (await Add(sales, reversed.RowVersion, "", "0", id)).StatusCode);
        var detail = (await sales.GetFromJsonAsync<ProjectApplicationDetail>(route))!;
        Assert.Equal(5000, detail.Application.Data.Input.BudgetAmounts!["Standard"]);
        Assert.Equal(119468, detail.Application.Data.Input.SettlementAmount);
        Assert.Equal(3, detail.BudgetChanges!.Entries.Count);
        var authorized = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(authorized with
        {
            Templates = authorized.Templates.Select(t => t with { Grants = t.Grants.Where(g =>
                g.Permission != add && g.Permission != receive).ToArray() }).ToArray()
        }, authorized.Revision, default);
        Assert.Empty(await Tasks());
        Assert.False((await View()).CanCompleteAdjustment);
        Assert.Equal(HttpStatusCode.Forbidden, (await Add(sales, reversed.RowVersion, "Standard", "10")).StatusCode);
        var upgraded = AuthorizationMigration.EnableBudgetAdditionDefaults(await repository.GetAuthorizationSettingsAsync(default));
        Assert.DoesNotContain(upgraded.Templates.SelectMany(t => t.Grants), g => g.Permission is add or receive);
    }

    [Fact]
    public async Task ProjectProductsRespectCompanyApprovalAndCategoryPermissions()
    {
        using var factory = new PdmApiFactory();
        using var admin = factory.CreateClient();
        using var applicant = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.Where(item => item.IsActive).ToArray();
        var company = companies[0].Id;
        var other = companies[1].Id;
        const string path = "/api/project-applications";
        const string categories = path + "/product-categories";
        const string manage = PermissionCodes.ProductCategoryManage;
        Authenticate(admin);
        admin.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "product-author", "立项人员", "unused",
            UserRole.ProductionViewer, true, RoleCode: "SalesAssistant", CompanyId: company), default);
        Authenticate(applicant, "product-author", nameof(UserRole.ProductionViewer));
        applicant.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.ProductCategoryDefaultsApplied);
        Assert.Contains(settings.Templates.Single(t => t.RoleCode == "Administrator").Grants, g => g.Permission == manage);
        Assert.DoesNotContain(settings.Templates.Single(t => t.RoleCode == "SalesAssistant").Grants, g => g.Permission == manage);
        var setup = new SaveProductCategories(0, [new(Guid.Empty, "泵", true), new(Guid.Empty, "阀", true)]);
        Assert.Equal(HttpStatusCode.Forbidden, (await applicant.PutAsJsonAsync(categories, setup)).StatusCode);
        var response = await admin.PutAsJsonAsync(categories, setup);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var catalog = (await response.Content.ReadFromJsonAsync<ProductCatalog>())!;
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync(categories, setup)).StatusCode);
        var pump = catalog.Categories[0];
        var valve = catalog.Categories[1];
        var store = (IProjectApplicationRepository)repository;
        Assert.Empty((await store.ReadProductCatalogAsync(other, default)).Categories);
        var view = (await applicant.GetFromJsonAsync<ProjectApplicationView>(path))!;
        Assert.False(view.CanManageProductCategories);
        var customer = view.Customers.First();
        ProjectProduct a = new(" 水泵 ", " A1 ", pump.Id, [" 新能源 ", "测试", "测试", "abc", "ABC"]);
        ProjectProduct b = new("电磁阀", "", valve.Id, ["出口"]);
        var input = new ProjectApplicationInput(customer.Id, customer.Name, "产品信息验收", null, new(2027, 3, 10),
            "product-author", [], "", false)
        {
            Products = [a,b], Contract = new("HT-001","交付设备"), SettlementLines = [new("设备","套",1,10)]
        };
        var invalid = input with { Products = [a, b with { CategoryId = Guid.NewGuid() }] };
        Assert.Equal(HttpStatusCode.BadRequest, (await applicant.PostAsJsonAsync(path, ApplicationRequest(invalid, 0))).StatusCode);
        Assert.Empty((await store.ReadProductCatalogAsync(company, default)).Tags);
        foreach (var missing in new IReadOnlyList<ProjectProduct>?[]
        {
            null, [], [a, b with { Name = " " }], [a, b with { CategoryId = null }],
            [a, b with { Tags = ["  "] }], [a with { Tags = [] }]
        })
        {
            var blocked = await applicant.PostAsJsonAsync(path, ApplicationRequest(input with { Products = missing }, 0, true));
            Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        }
        var partial = input with { Products = [new("", "型号先填", null, [])] };
        var incomplete = await applicant.PostAsJsonAsync(path, ApplicationRequest(partial, 0));
        incomplete.EnsureSuccessStatusCode();
        var incompleteDraft = (await incomplete.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal("型号先填", Assert.Single(incompleteDraft.Data.Input.Products!).Model);
        Assert.Equal(HttpStatusCode.BadRequest, (await applicant.PutAsJsonAsync($"{path}/{incompleteDraft.Id}",
            ApplicationRequest(partial with { Products = null }, incompleteDraft.RowVersion, true))).StatusCode);
        var saved = await applicant.PostAsJsonAsync(path, ApplicationRequest(input, 0));
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var draft = (await saved.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(["新能源","测试","abc"], draft.Data.Input.Products![0].Tags);
        Assert.Equal("水泵", draft.Data.Input.Products[0].Name);
        Assert.Equal(4, (await applicant.GetFromJsonAsync<ProjectApplicationView>(path))!.ProductCatalog!.Tags.Count);
        Assert.Empty((await store.ReadProductCatalogAsync(other, default)).Tags);
        var changes = new SaveProductCategories(catalog.Revision, [valve with { Name = "阀门" }, pump with { Enabled = false }]);
        Assert.True((await admin.PutAsJsonAsync(categories, changes)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await applicant.PostAsJsonAsync(path, ApplicationRequest(input, 0))).StatusCode);
        var reordered = (await applicant.GetFromJsonAsync<ProjectApplicationView>(path))!.ProductCatalog!;
        Assert.Equal([valve.Id, pump.Id], reordered.Categories.Select(c => c.Id));
        var route = $"{path}/{draft.Id}";
        var submitted = await applicant.PutAsJsonAsync(route, ApplicationRequest(input with { Products = null }, draft.RowVersion, true));
        Assert.True(submitted.IsSuccessStatusCode, await submitted.Content.ReadAsStringAsync());
        var pending = (await submitted.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(2, pending.Data.Input.Products!.Count);
        Assert.Equal(HttpStatusCode.BadRequest, (await applicant.PutAsJsonAsync(route,
            ApplicationRequest(input with { Products = [b with { Tags = [] }] }, pending.RowVersion))).StatusCode);
        var approval = await admin.PostAsJsonAsync(route + "/approve", new ProjectApplicationApprovalInput(pending.RowVersion,
            customer.Id, "P", 2, 1, "0301", null, "", input with { Products = [] }));
        Assert.True(approval.IsSuccessStatusCode, await approval.Content.ReadAsStringAsync());
        var projectId = (await approval.Content.ReadFromJsonAsync<ProjectApplication>())!.ProjectId!.Value;
        var projects = (await admin.GetFromJsonAsync<Project[]>("/api/projects"))!;
        var project = projects.Single(p => p.Id == projectId);
        Assert.Equal(2, project.ProductFilters!.Count);
        Assert.Equal("水泵", project.ProductFilters[0].Name);
        Assert.Equal("电磁阀", project.ProductFilters[1].Name);
        Assert.Equal("阀门", project.ProductFilters[1].CategoryName);
        Assert.Equal(1, project.ProductFilters[0].CategoryOrder);
        Assert.Equal(0, project.ProductFilters[1].CategoryOrder);
        var contact = (await admin.GetFromJsonAsync<ProjectContactInformationView>($"/api/projects/{projectId}/contact-information"))!;
        Assert.Equal("A1", contact.Products[0].Model);
        Assert.Equal("出口", Assert.Single(contact.Products[1].Tags));
        Assert.Null((await ProjectProducts.WithFiltersAsync([project with { CanReadContent = false, ProductFilters = null }], store, default))[0].ProductFilters);
        settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.RoleCode != "Administrator" ? t :
                t with { Grants = t.Grants.Where(g => g.Permission != manage).ToArray() }).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PutAsJsonAsync(categories, changes)).StatusCode);
        var after = AuthorizationMigration.EnableProductCategoryDefaults(await repository.GetAuthorizationSettingsAsync(default));
        Assert.DoesNotContain(after.Templates.Single(t => t.RoleCode == "Administrator").Grants, g => g.Permission == manage);
    }

    private static async Task<ProjectProduct[]> SampleProducts(IPdmRepository repository, Guid company)
    {
        var catalog = await ((IProjectApplicationRepository)repository).SaveCategoriesAsync(company,
            new(0, [new(Guid.Empty, "设备", true)]), default);
        return [new("水泵", "", catalog.Categories.Single().Id, ["测试"])];
    }

    private static SaveProjectApplicationInput ApplicationRequest(ProjectApplicationInput input, long version, bool submit = false) =>
        new(input, version, submit)
        {
            PresalesReviewed = true,
            PresalesItems = ProjectApplicationPresalesChecklist.NewItems()
                .Select(item => new ProjectApplicationPresalesItemInput(item.Key, item.Name, ProjectApplicationPresalesChecklist.NotApplicable, "测试无此项资料"))
                .ToArray()
        };

    private static void Authenticate(HttpClient client, string username = "admin", string role = "Administrator")
    {
        var jwt = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, username), new(ClaimTypes.Role, role)],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PresalesAccessAllowsAssignedCollaborationOrCompanyMaintenance(bool companyMaintenance)
    {
        using var factory = new PdmApiFactory();
        using var applicant = factory.CreateClient();
        using var collaborator = factory.CreateClient();
        using var unrelated = factory.CreateClient();
        using var approver = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.Where(item => item.IsActive).ToArray();
        var company = companies.First().Id;
        var otherCompany = companies.First(item => item.Id != company).Id;
        var collaboratorRole = companyMaintenance ? "SalesAssistant" : "SalesManager";
        foreach (var (client, name, role, roleCode) in new[]
        {
            (applicant, "checklist-applicant", UserRole.ProductionViewer, "SalesAssistant"),
            (collaborator, "checklist-collaborator", UserRole.ProductionViewer, collaboratorRole),
            (unrelated, "checklist-unrelated", UserRole.ProductionViewer, "PresalesEngineer"),
            (approver, "checklist-approver", UserRole.PlanningManager, "PlanningManager")
        })
        {
            await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), name, "测试人员", "unused", role, true, RoleCode: roleCode, CompanyId: company), default);
            client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
            Authenticate(client, name, role.ToString());
        }

        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.ProjectApplicationPresalesMaintenanceDefaultsApplied);
        Assert.Contains(settings.Templates.Single(role => role.RoleCode == "Administrator").Grants,
            grant => grant.Permission == PermissionCodes.ProjectApplicationPresalesMaintain);
        Assert.DoesNotContain(settings.Templates.Single(role => role.RoleCode == "SalesAssistant").Grants,
            grant => grant.Permission == PermissionCodes.ProjectApplicationPresalesMaintain);
        if (companyMaintenance)
        {
            await repository.SetUserCompanyScopeAsync("checklist-collaborator", company, false, [otherCompany], "fixture", default);
            await repository.SaveAuthorizationSettingsAsync(settings with
            {
                Templates = settings.Templates.Select(template => template.RoleCode != collaboratorRole ? template : template with
                {
                    Grants = [.. template.Grants, new(PermissionCodes.ProjectApplicationPresalesMaintain, [$"company:{company:D}"])]
                }).ToArray()
            }, settings.Revision, default);
        }

        const string path = "/api/project-applications";
        var customer = (await applicant.GetFromJsonAsync<ProjectApplicationView>(path))!.Customers.First();
        var input = new ProjectApplicationInput(customer.Id, customer.Name, "售前清单端到端", null, new(2027, 2, 20),
            "checklist-collaborator", companyMaintenance ? [] : ["checklist-collaborator"], "内部备注", false)
            { Products = await SampleProducts(repository, company), Contract = new("HT-001", "交付设备"), SettlementLines = [new("设备", "套", 1, 10)] };
        Assert.Equal(HttpStatusCode.BadRequest, (await applicant.PostAsJsonAsync(path, new SaveProjectApplicationInput(input, 0, true))).StatusCode);
        var created = await applicant.PostAsJsonAsync(path, new SaveProjectApplicationInput(input, 0));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var draft = (await created.Content.ReadFromJsonAsync<ProjectApplication>())!;
        var route = $"{path}/{draft.Id}";
        Assert.Equal(HttpStatusCode.Forbidden, (await unrelated.GetAsync(route)).StatusCode);
        Assert.Empty((await unrelated.GetFromJsonAsync<ProjectApplicationView>(path))!.Applications);
        Assert.Single((await collaborator.GetFromJsonAsync<ProjectApplicationView>(path))!.Applications);
        var visible = (await collaborator.GetFromJsonAsync<ProjectApplicationDetail>(route))!;
        Assert.True(visible.CanConfirmPresales);
        Assert.False(visible.CanEdit);
        Assert.False(visible.CanApprove);
        Assert.True(visible.Application.PresalesOnly);
        Assert.Null(visible.Application.Data.Input.Contract);
        Assert.Null(visible.Application.Data.Input.SettlementLines);
        Assert.Empty(visible.History);
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.PutAsJsonAsync(route, ApplicationRequest(input, draft.RowVersion, true))).StatusCode);
        if (companyMaintenance)
        {
            using var crossCompany = new HttpRequestMessage(HttpMethod.Put, route + "/presales")
            {
                Content = JsonContent.Create(new SaveProjectApplicationPresalesChecklist(draft.RowVersion, [], []))
            };
            crossCompany.Headers.Add("X-Company-Id", otherCompany.ToString());
            Assert.Equal(HttpStatusCode.Unauthorized, (await collaborator.SendAsync(crossCompany)).StatusCode);
        }

        var uploads = route + "/presales-uploads";
        async Task<Guid> Upload(string name, byte[] content)
        {
            var begun = await collaborator.PostAsJsonAsync(uploads, new { fileName = name, totalLength = content.Length, sha256 = Convert.ToHexString(SHA256.HashData(content)) });
            Assert.True(begun.IsSuccessStatusCode, await begun.Content.ReadAsStringAsync());
            var id = (await begun.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.Forbidden, (await unrelated.PutAsync($"{uploads}/{id}/chunks/0", new ByteArrayContent(content))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await collaborator.PutAsync($"{uploads}/{id}/chunks/0", new ByteArrayContent(content))).StatusCode);
            var completed = await collaborator.PostAsync($"{uploads}/{id}/complete", null);
            Assert.True(completed.IsSuccessStatusCode, await completed.Content.ReadAsStringAsync());
            return id;
        }

        var timer = Stopwatch.StartNew();
        var original = await Upload("品牌清单.txt", "品牌资料"u8.ToArray());
        var rows = ApplicationRequest(input, draft.RowVersion).PresalesItems!.Select(item => item.Key switch
        {
            "technical-agreement" => item with { Status = "pending", Note = "等客户签回", Responsible = companyMaintenance ? "checklist-applicant" : "checklist-collaborator", DueDate = new(2027, 1, 15) },
            "brand-list" => item with { Status = "provided", Note = null, FileIds = [original] },
            _ => item
        }).ToArray();
        var one = await collaborator.PutAsJsonAsync(route + "/presales", new SaveProjectApplicationPresalesChecklist(draft.RowVersion, rows, [original]));
        Assert.True(one.IsSuccessStatusCode, await one.Content.ReadAsStringAsync());
        var stage = (await one.Content.ReadFromJsonAsync<ProjectApplicationDetail>())!.Application;
        Assert.Equal("checklist-collaborator", stage.PresalesItems![0].ConfirmedBy);
        var checksElapsed = timer.ElapsedMilliseconds;
        Assert.Equal(HttpStatusCode.BadRequest, (await applicant.PutAsJsonAsync(route, new SaveProjectApplicationInput(input, stage.RowVersion, true))).StatusCode);
        var submit = await applicant.PutAsJsonAsync(route, new SaveProjectApplicationInput(input, stage.RowVersion, true) { PresalesReviewed = true });
        Assert.True(submit.IsSuccessStatusCode, await submit.Content.ReadAsStringAsync());
        var submitted = (await submit.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal("checklist-applicant", submitted.PresalesReviewedBy);
        Assert.Equal("pending", submitted.PresalesItems![0].Status);
        Assert.Equal(HttpStatusCode.Conflict, (await collaborator.PutAsJsonAsync(route + "/presales", new SaveProjectApplicationPresalesChecklist(submitted.RowVersion, rows, []))).StatusCode);
        var approvedResponse = await approver.PostAsJsonAsync(route + "/approve", new ProjectApplicationApprovalInput(submitted.RowVersion, customer.Id, "P", 2, 1, "0301", null, "接受待补技术协议"));
        Assert.True(approvedResponse.IsSuccessStatusCode, await approvedResponse.Content.ReadAsStringAsync());
        var approved = (await approvedResponse.Content.ReadFromJsonAsync<ProjectApplication>())!;

        timer.Restart();
        var supplementBytes = "技术协议"u8.ToArray();
        var added = await Upload("技术协议.txt", supplementBytes);
        var request = new SupplementProjectApplicationPresalesItem(approved.RowVersion, [added]);
        var supplementPath = route + "/presales/technical-agreement/supplement";
        var replacement = await collaborator.PostAsJsonAsync(supplementPath, request);
        Assert.True(replacement.IsSuccessStatusCode, await replacement.Content.ReadAsStringAsync());
        var supplemented = (await replacement.Content.ReadFromJsonAsync<ProjectApplicationDetail>())!.Application;
        Assert.Equal(HttpStatusCode.Conflict, (await collaborator.PostAsJsonAsync(supplementPath, request)).StatusCode);
        Assert.Equal(approved.ProjectId, supplemented.ProjectId);
        Assert.Equal(approved.Status, supplemented.Status);
        Assert.Equal(submitted.Revision, supplemented.Revision);
        Assert.Equal("provided", supplemented.PresalesItems![0].Status);
        Assert.Equal(original, Assert.Single(supplemented.PresalesFiles).Id);
        Assert.Equal(added, Assert.Single(supplemented.PresalesSupplementFiles).Id);
        Assert.Equal(supplementBytes, await collaborator.GetByteArrayAsync(route + $"/presales/files/{added}"));
        Assert.Equal(HttpStatusCode.Forbidden, (await unrelated.GetAsync(route + $"/presales/files/{added}")).StatusCode);
        var final = (await applicant.GetFromJsonAsync<ProjectApplicationDetail>(route))!;
        Assert.Equal("pending", final.History.Single(entry => entry.Action == "提交申请").PresalesItems![0].Status);
        var projectFiles = factory.Services.GetRequiredService<IProjectFileRepository>();
        var stored = await projectFiles.ListAsync(approved.ProjectId!.Value, null, false, default);
        Assert.Contains(stored, file => file.CurrentVersion?.Id == added && file.CurrentVersion.DownloadOnly);
        Console.WriteLine($"4 项售前资料，文件 12 字节，上传和协同确认 {checksElapsed} 毫秒，补件、归档及回读 {timer.ElapsedMilliseconds} 毫秒。");

        var extra = await Upload("验收标准.txt", "客户验收标准"u8.ToArray());
        var custom = await collaborator.PostAsJsonAsync(route + $"/presales/{Guid.NewGuid():D}/supplement",
            new SupplementProjectApplicationPresalesItem(supplemented.RowVersion, [extra], "验收标准"));
        Assert.True(custom.IsSuccessStatusCode, await custom.Content.ReadAsStringAsync());
        var withExtra = (await custom.Content.ReadFromJsonAsync<ProjectApplicationDetail>())!.Application;
        Assert.Contains(withExtra.PresalesItems!, item => item.Name == "验收标准" && item.FileIds.Single() == extra);
        settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.ProjectApplicationPresalesDefaultsApplied);
        var permission = companyMaintenance ? PermissionCodes.ProjectApplicationPresalesMaintain : PermissionCodes.ProjectApplicationPresalesConfirm;
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(template => template.RoleCode != collaboratorRole ? template : template with
            {
                Grants = template.Grants.Where(grant => grant.Permission != permission).ToArray()
            }).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.GetAsync(route + $"/presales/files/{added}")).StatusCode);
    }

    [Fact]
    public async Task PresalesFilesBindToTheApplicantAndArchiveOnceWithProjectCreation()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        const string applications = "/api/project-applications";
        const string uploads = applications + "/presales-uploads";
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First().Id;
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "admin", "系统管理员", "unused", UserRole.Administrator, true, CompanyId: company), default);
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "presales-peer", "另一位申请人", "unused", UserRole.Engineer, true, CompanyId: company), default);
        await ApiTestAuthorization.GrantRoleAsync(repository, nameof(UserRole.Engineer), PermissionCodes.ProjectApplicationSubmit);
        var attachments = new (string Name, string ArchivedName, byte[] Bytes)[]
        {
            ("横梁4.SLDPRT", "横梁4.SLDPRT", Enumerable.Repeat((byte)'A', 5 * 1024 * 1024).ToArray()),
            ("横梁4.SLDPRT", "横梁4 (2).SLDPRT", "第二份原件"u8.ToArray()),
            ("设备程序.exe", "设备程序.exe", "inert file fixture"u8.ToArray()),
            ("安装包.msi", "安装包.msi", "inert file fixture"u8.ToArray()),
            ("调试脚本.ps1", "调试脚本.ps1", "inert file fixture"u8.ToArray()),
            ("现场图片.png", "现场图片.png", "image-labelled fixture"u8.ToArray()),
        };
        var uploadIds = new List<Guid>();
        var clock = Stopwatch.StartNew();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(uploads, new { fileName = "客户资料.txt", totalLength = 1, sha256 = new string('0', 64) })).StatusCode);
        Authenticate(client);
        foreach (var (fileName, _, bytes) in attachments)
        {
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
            using var startResponse = await client.PostAsJsonAsync(uploads, new { fileName, totalLength = bytes.Length, sha256 });
            Assert.True(startResponse.IsSuccessStatusCode, await startResponse.Content.ReadAsStringAsync());
            var session = await startResponse.Content.ReadFromJsonAsync<JsonElement>();
            var id = session.GetProperty("id").GetGuid();
            var size = session.GetProperty("chunkSize").GetInt32();
            using (var unfinished = await client.PostAsync($"{uploads}/{id}/complete", null))
                Assert.Equal(HttpStatusCode.Conflict, unfinished.StatusCode);
            for (var offset = 0; offset < bytes.Length; offset += size)
            {
                using var chunk = new ByteArrayContent(bytes, offset, Math.Min(size, bytes.Length - offset));
                using var written = await client.PutAsync($"{uploads}/{id}/chunks/{offset / size}", chunk);
                Assert.Equal(HttpStatusCode.NoContent, written.StatusCode);
            }
            for (var retry = 0; retry < 2; retry++)
            {
                using var complete = await client.PostAsync($"{uploads}/{id}/complete", null);
                Assert.True(complete.IsSuccessStatusCode, await complete.Content.ReadAsStringAsync());
                Assert.Equal(new ProjectApplicationPresalesFile(id, fileName, bytes.Length),
                    await complete.Content.ReadFromJsonAsync<ProjectApplicationPresalesFile>());
            }
            uploadIds.Add(id);
        }
        var uploadElapsed = clock.ElapsedMilliseconds;
        var draftInput = new ProjectApplicationInput(null, "", "", null, null, "", [], "", true);
        var selected = ApplicationRequest(draftInput, 0) with { PresalesFileIds = uploadIds };
        using var peer = factory.CreateClient();
        Authenticate(peer, "presales-peer", nameof(UserRole.Engineer));
        Assert.Equal(HttpStatusCode.Conflict, (await peer.PostAsJsonAsync(applications, selected)).StatusCode);
        var draft = (await (await client.PostAsJsonAsync(applications, selected)).Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(uploadIds, draft.PresalesFiles.Select(file => file.Id));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(applications, selected)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{uploads}/{uploadIds[0]}")).StatusCode);
        Assert.Equal(uploadIds, (await client.GetFromJsonAsync<ProjectApplicationDetail>($"{applications}/{draft.Id}"))!.Application.PresalesFiles.Select(file => file.Id));

        var view = (await client.GetFromJsonAsync<ProjectApplicationView>(applications))!;
        var customer = view.Customers.First();
        var data = draftInput with { Products = await SampleProducts(repository, company), CustomerId = customer.Id, CustomerName = customer.Name, ProjectName = "售前归档验证", DeliveryDate = new(2027, 1, 15),
            SalesUsername = "admin", PresalesUsernames = ["admin"], IsSpecial = false, Contract = new("HT-PRESALES", "一套设备") };
        var submitted = (await (await client.PutAsJsonAsync($"{applications}/{draft.Id}", ApplicationRequest(data, draft.RowVersion, true)))
            .Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(uploadIds, submitted.PresalesFiles.Select(file => file.Id));
        var approval = new ProjectApplicationApprovalInput(submitted.RowVersion, customer.Id, "P", 2, 1, "0301", null, "通过");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{applications}/{draft.Id}/approve", approval)).StatusCode);
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "archive-reviewer", "独立审核人",
            "unused", UserRole.PlanningManager, true, CompanyId: company), default);
        Authenticate(client, "archive-reviewer", nameof(UserRole.PlanningManager));
        clock.Restart();
        var receipts = await Task.WhenAll(client.PostAsJsonAsync($"{applications}/{draft.Id}/approve", approval),
            client.PostAsJsonAsync($"{applications}/{draft.Id}/approve", approval));
        foreach (var receipt in receipts) Assert.True(receipt.IsSuccessStatusCode, await receipt.Content.ReadAsStringAsync());
        var approved = (await receipts[0].Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(approved.ProjectId, (await receipts[1].Content.ReadFromJsonAsync<ProjectApplication>())!.ProjectId);
        var approvalElapsed = clock.ElapsedMilliseconds;
        var projectId = approved.ProjectId!.Value;
        Authenticate(client);
        var budgetPath = $"/api/projects/{projectId}/budget";
        var empty = (await client.GetFromJsonAsync<ProjectBudgetView>(budgetPath))!;
        Assert.True(empty.CanEditSettlement);
        Assert.Null(empty.BonusAmount);
        var supplement = new SaveProjectSettlementCommand([new("设备", "套", 2, 150000)], empty.RowVersion);
        var denied = await peer.PutAsJsonAsync(budgetPath + "/settlement", supplement);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var attempts = await Task.WhenAll(client.PutAsJsonAsync(budgetPath + "/settlement", supplement),
            client.PutAsJsonAsync(budgetPath + "/settlement", supplement));
        var ok = Assert.Single(attempts, result => result.IsSuccessStatusCode);
        Assert.Single(attempts, result => result.StatusCode == HttpStatusCode.Conflict);
        var supplemented = (await ok.Content.ReadFromJsonAsync<ProjectBudgetView>())!;
        Assert.Equal(300000m, supplemented.SettlementAmount);
        Assert.Equal(1500m, supplemented.BonusAmount);
        Assert.False(supplemented.CanEditSettlement);
        Assert.False(supplemented.SettlementFromApplication);
        Assert.Empty((await client.GetFromJsonAsync<ProjectApplicationDetail>($"{applications}/{draft.Id}"))!.Application.Data.Input.SettlementLines ?? []);

        var folders = await repository.ListProjectFoldersAsync(projectId, "admin", UserRole.Administrator, default);
        var folder = Assert.Single(folders, item => item.TemplateKey == ProjectApplicationPresales.FolderKey);
        var files = await factory.Services.GetRequiredService<IProjectFileRepository>().ListAsync(projectId, folder.Id, false, default);
        Assert.Equal(attachments.Length, files.Count);
        for (var index = 0; index < uploadIds.Count; index++)
        {
            var file = Assert.Single(files, value => value.CurrentVersion?.Id == uploadIds[index]);
            Assert.Equal(attachments[index].ArchivedName, file.FileName);
            Assert.Equal(1, file.CurrentVersion!.VersionNumber);
            Assert.True(file.CurrentVersion.DownloadOnly);
            Assert.Equal("content.bin", Path.GetFileName(file.CurrentVersion.StorageRelativePath));
            using var download = await client.GetAsync($"/api/projects/{projectId}/files/{file.Id}/content?download=false");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("application/octet-stream", download.Content.Headers.ContentType?.MediaType);
            Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
            Assert.Equal("nosniff", Assert.Single(download.Headers.GetValues("X-Content-Type-Options")));
            var bytes = await download.Content.ReadAsByteArrayAsync();
            Assert.Equal(Convert.ToHexString(SHA256.HashData(attachments[index].Bytes)), Convert.ToHexString(SHA256.HashData(bytes)));
            using var preview = await client.GetAsync($"/api/projects/{projectId}/files/{file.Id}/preview");
            Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
        }
        var galleryFolder = Assert.Single(folders, item => item.FolderKey == ProjectGalleryMedia.FolderKey);
        var image = Assert.Single(files, item => item.FileName == "现场图片.png");
        using var moved = await client.PostAsJsonAsync($"/api/projects/{projectId}/files/{image.Id}/move", new { folderId = galleryFolder.Id });
        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync());
        var galleryUrl = $"/api/projects/{projectId}/gallery";
        var gallery = await client.GetFromJsonAsync<ProjectGalleryPage>(galleryUrl);
        Assert.DoesNotContain(gallery!.Items, item => item.Id == image.Id);
        using var playback = await client.GetAsync($"{galleryUrl}/{image.Id}/{image.CurrentVersion!.Id}/media");
        Assert.Equal(HttpStatusCode.NotFound, playback.StatusCode);
        using var movedPreview = await client.GetAsync($"/api/projects/{projectId}/files/{image.Id}/preview");
        Assert.Equal(HttpStatusCode.BadRequest, movedPreview.StatusCode);

        var executable = new { fileName = "设备程序.exe", totalLength = 1, sha256 = new string('A', 64) };
        using var direct = await client.PostAsJsonAsync($"/api/projects/{projectId}/folders/{folder.Id}/file-uploads", executable);
        Assert.True(direct.IsSuccessStatusCode, await direct.Content.ReadAsStringAsync());
        var directUpload = (await direct.Content.ReadFromJsonAsync<ProjectFileUploadSession>())!;
        Assert.True(directUpload.DownloadOnly);
        using var forbidden = await client.PostAsJsonAsync($"/api/projects/{projectId}/folders/{galleryFolder.Id}/file-uploads", executable);
        Assert.Equal(HttpStatusCode.BadRequest, forbidden.StatusCode);
        using var cancelled = await client.DeleteAsync($"/api/project-file-uploads/{directUpload.Id}");
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        Console.WriteLine($"售前资料 {attachments.Sum(file => file.Bytes.Length)} 字节、{attachments.Length} 份文件，上传及回执重试 {uploadElapsed} ms，并发审批及原子归档 {approvalElapsed} ms（本机内存测试库，首次启动宿主）。");
    }

    [Fact]
    public async Task HttpWorkflowAcceptsNullOrderDateAndPreservesSubmissionAndApproval()
    {
        var clock = new DingTalkConfigurationTests.BindingClock();
        using var baseFactory = new PdmApiFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var client = factory.CreateClient();
        const string path = "/api/project-applications";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        Authenticate(client);
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First().Id;
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "admin", "兼任事业部负责人的管理员", "unused", UserRole.Administrator, true, CompanyId: company), default);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/settings/dingtalk", new
        {
            enabled = true, corpId = "test-corp", appKey = "test-key", appSecret = "unused-secret",
            robotCode = "robot-test", publicUrl = "http://192.168.2.8:5173", expectedRowVersion = 0
        })).StatusCode);
        var defaultAccess = (await client.GetFromJsonAsync<ProjectApplicationView>(path))!;
        Assert.True(defaultAccess.CanViewBudget);
        Assert.True(defaultAccess.CanEditBudget);
        Assert.False(defaultAccess.RequiresBudget);
        var firstPerson = defaultAccess.People.First().Username;
        var withoutBudget = new ProjectApplicationInput(null, "新客户", "预算另行补充", null, new(2026, 12, 30), firstPerson, [firstPerson], "", true)
            { Products = await SampleProducts(repository, company) };
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path, ApplicationRequest(withoutBudget, 0, true))).StatusCode);
        var division = await repository.SaveOrganizationUnitAsync(new(null, company, null, "QA-BUDGET", "测试事业部", OrganizationUnitKind.BusinessDivision, true, 0), default);
        await repository.SetOrganizationUnitManagersAsync(division.Id, "admin", [], default);
        var view = (await client.GetFromJsonAsync<ProjectApplicationView>(path))!;
        Assert.True(view.CanApply); Assert.True(view.CanApprove);
        Assert.False(view.RequiresBudget);
        var missingBudget = await client.PostAsJsonAsync(path, ApplicationRequest(withoutBudget, 0, true));
        Assert.Equal(HttpStatusCode.OK, missingBudget.StatusCode);
        var deferred = (await missingBudget.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Empty(deferred.Data.Input.SettlementLines ?? []);
        Assert.DoesNotContain(deferred.Data.Input.BudgetAmounts?.Values ?? [], amount => amount.HasValue);
        var person = view.People.First();
        var input = new ProjectApplicationInput(null, "提前启动新客户", "HTTP特殊立项", null, new(2026, 12, 30), person.Username, [person.Username], "合同未签", true)
        {
            BudgetAmounts = ProjectBudgetCategories.All.ToDictionary(category => category,
                category => (decimal?)(category == "Standard" ? 123.45m : category == ProjectBudgetCategories.Reserve ? 10m : 0m)),
            Products = withoutBudget.Products,
            SettlementLines = [new("申请设备款", "台", 2, 123.45m), new("免费配件", "套", 1, 0)]
        };
        var request = JsonSerializer.SerializeToNode(ApplicationRequest(input, 0, true), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        request["data"]!.AsObject().Remove("presalesUsernames");
        request["data"]!["settlementAmount"] = 999999m;
        request["data"]!["settlementLines"]![0]!["subtotal"] = 999999m;
        var createdResponse = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.OK, createdResponse.StatusCode);
        var created = (await createdResponse.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Matches("^LX[0-9]{8}-[0-9]{4}$", created.Number);
        Assert.Null(created.Data.Input.OrderDate);
        Assert.Empty(created.Data.Input.PresalesUsernames);
        Assert.Equal(246.90m, created.Data.Input.SettlementAmount);
        using (var responseJson = JsonDocument.Parse(await createdResponse.Content.ReadAsStringAsync()))
            Assert.Equal(246.90m, responseJson.RootElement.GetProperty("data").GetProperty("input").GetProperty("settlementAmount").GetDecimal());
        Assert.True((await client.GetFromJsonAsync<ProjectApplicationDetail>($"{path}/{created.Id}"))!.CanEdit);
        var revisedInput = input with { ProjectName = "HTTP申请人修改后", DeliveryDate = new(2027, 1, 20) };
        var revisedResponse = await client.PutAsJsonAsync($"{path}/{created.Id}", ApplicationRequest(revisedInput, created.RowVersion));
        Assert.Equal(HttpStatusCode.OK, revisedResponse.StatusCode);
        var revised = (await revisedResponse.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(created.Number, revised.Number);
        Assert.Equal("待审批", revised.Status);
        Assert.Equal(2, revised.Revision);
        var finalInput = revisedInput with { ProjectName = "HTTP审批后最终项目", OrderDate = new(2026, 11, 2), Remarks = "审批修改的备注", IsSpecial = false,
            Contract = new("HT-2026-01", "约定交付设备一套"),
            PresalesUsernames = [],
            BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = 100m, ["MechanicalDesign"] = 4m, [ProjectBudgetCategories.Reserve] = 0m },
            SettlementLines = [new("批准设备款", "台", 3, 120.25m, "批准结算"), new("免费配件", "套", 1, 0)] };
        var approval = new ProjectApplicationApprovalInput(revised.RowVersion, view.Customers.First().Id, "P", 2, 1, "0301", null, "批准提前立项", finalInput);
        var ownDetail = (await client.GetFromJsonAsync<ProjectApplicationDetail>($"{path}/{created.Id}"))!;
        Assert.False(ownDetail.CanApprove);
        Assert.True(ownDetail.CanWithdraw);
        var applicantList = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.False(applicantList.GetProperty("applications").EnumerateArray().Single(row =>
            row.GetProperty("id").GetGuid() == created.Id).GetProperty("canApprove").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{path}/{created.Id}/approve", approval)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{path}/{created.Id}/return", new ProjectApplicationActionInput(revised.RowVersion, "退回"))).StatusCode);
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "independent-approver", "独立审批人",
            "unused", UserRole.Administrator, true, CompanyId: company), default);
        Authenticate(client, "independent-approver");
        Assert.True((await client.GetFromJsonAsync<ProjectApplicationDetail>($"{path}/{created.Id}"))!.CanApprove);
        Assert.True((await client.GetFromJsonAsync<ProjectApplicationView>(path))!.Applications.Single(row => row.Id == created.Id).CanApprove);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{path}/{created.Id}/approve", approval with { ExpectedRowVersion = created.RowVersion })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{path}/{created.Id}/return", new ProjectApplicationActionInput(revised.RowVersion, ""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{path}/{created.Id}/approve", approval with { ProjectData = finalInput with { Contract = null } })).StatusCode);
        var overrun = await client.PostAsJsonAsync($"{path}/{created.Id}/approve", approval with
        {
            ProjectData = finalInput with { BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = 134m } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, overrun.StatusCode);
        Assert.Contains("0.55 元", (await overrun.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        var afterOverrun = (await client.GetFromJsonAsync<ProjectApplicationDetail>($"{path}/{created.Id}"))!.Application;
        Assert.Null(afterOverrun.ProjectId);
        Assert.Equal(revised.RowVersion, afterOverrun.RowVersion);
        var approvedAt = clock.Now;
        var approveResponse = await client.PostAsJsonAsync($"{path}/{created.Id}/approve", approval);
        Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);
        var approved = (await approveResponse.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.NotNull(approved.ProjectId);
        var priorAuthorization = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(priorAuthorization with
        {
            Templates = priorAuthorization.Templates.Select(role => role.RoleCode == nameof(UserRole.Administrator)
                ? role with { Grants = role.Grants.Where(grant => grant.Permission != AuthorizationActions.ProjectDingTalkBindingManage).ToArray() }
                : role).ToArray()
        }, priorAuthorization.Revision, default);
        var bindingPath = $"/api/projects/{approved.ProjectId}/dingtalk";
        var bindingView = await client.GetFromJsonAsync<JsonElement>(bindingPath);
        Assert.False(bindingView.GetProperty("canManage").GetBoolean());
        Assert.Equal(JsonValueKind.Null, bindingView.GetProperty("bindingCommand").ValueKind);
        clock.Now = approvedAt.AddMinutes(3);
        var prepared = factory.Services.GetRequiredService<DingTalkProjectBindingCodes>()
            .Prepare(approved.ProjectId.Value, approved.ProjectCode!, company, "test-key", "robot-test")!;
        Assert.Null(prepared.Issuer);
        Assert.Equal(approvedAt.AddMinutes(15), prepared.ExpiresAt);
        await ApiTestAuthorization.GrantRoleAsync(repository, nameof(UserRole.Administrator), AuthorizationActions.ProjectDingTalkBindingManage);
        bindingView = await client.GetFromJsonAsync<JsonElement>(bindingPath);
        Assert.Equal($"绑定项目 {approved.ProjectCode} {prepared.Code}", bindingView.GetProperty("bindingCommand").GetString());
        Assert.Equal(clock.Now.AddMinutes(15), bindingView.GetProperty("bindingCommandExpiresAt").GetDateTimeOffset());
        Assert.Equal(ProjectApplicationService.Approved, approved.Status);
        Assert.Equal(finalInput.Contract, approved.Contract);
        var legacyContract = await client.GetFromJsonAsync<ProjectApplicationContractLookup>($"{path}/projects/{approved.ProjectId}/contract");
        Assert.Equal(finalInput.Contract, legacyContract!.Contract);
        var budget = (await factory.Services.GetRequiredService<IProjectBudgetRepository>().FindAsync(approved.ProjectId.Value, default))!;
        Assert.Equal(133.45m, budget.Lines.Sum(line => line.BudgetAmount));
        Assert.Equal(29.45m, budget.Lines.Single(line => line.Category == ProjectBudgetCategories.Reserve).BudgetAmount);
        Assert.Equal(360.75m, ProjectApplicationSettlements.Total(budget.SettlementLines));
        var budgetView = (await client.GetFromJsonAsync<ProjectBudgetView>($"/api/projects/{approved.ProjectId}/budget"))!;
        Assert.False(budgetView.CanEditSettlement);
        Assert.Equal(360.75m, budgetView.SettlementAmount);
        Assert.Equal("批准结算", budgetView.SettlementLines![0].Note);
        var project = Assert.Single((await client.GetFromJsonAsync<List<Project>>("/api/projects"))!, x => x.Id == approved.ProjectId);
        Assert.Equal(finalInput.ProjectName, project.Name);
        Assert.Equal(finalInput.OrderDate, project.SignedDate);
        Assert.Equal(finalInput.DeliveryDate, project.DeliveryDate);
        Assert.False(project.IsSpecialInitiation);
        var repeated = (await (await client.PostAsJsonAsync($"{path}/{created.Id}/approve", approval)).Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(approved.ProjectId, repeated.ProjectId);
        Authenticate(client);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{path}/{created.Id}/approve", approval)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"{path}/{created.Id}", ApplicationRequest(input with { ProjectName = "非法覆盖" }, approved.RowVersion))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{path}/projects/{approved.ProjectId}/order-date", new ProjectOrderDateInput(new(2026, 11, 3), finalInput.OrderDate))).StatusCode);
        var detail = (await client.GetFromJsonAsync<ProjectApplicationDetail>($"{path}/{created.Id}"))!;
        Assert.Equal(3, detail.History.Count);
        Assert.All(detail.History, x => Assert.Null(x.Data.Input.OrderDate));
        Assert.Equal("HTTP特殊立项", detail.History[0].Data.Input.ProjectName);
        Assert.Equal("HTTP申请人修改后", detail.Application.Data.Input.ProjectName);
        Assert.Equal(finalInput.ProjectName, detail.History.Last().ApprovedData!.Input.ProjectName);
        Assert.Equal(finalInput.OrderDate, detail.History.Last().ApprovedData!.Input.OrderDate);
        Assert.All(detail.History, entry => Assert.Equal(246.90m, entry.Data.Input.SettlementAmount));
        Assert.Equal(360.75m, detail.History.Last().ApprovedData!.Input.SettlementAmount);
        Assert.Equal("批准提前立项", detail.History.Last().Comment);
        Assert.False(detail.CanEdit);
        Assert.True(detail.Application.Data.CanViewBudget);
        Assert.False(detail.Application.Data.CanEditBudget);
        Assert.False(detail.Application.Data.RequiresBudget);
        Assert.Equal(123.45m, detail.Application.Data.Input.BudgetAmounts!["Standard"]);
        Assert.Equal(10m, detail.Application.Data.Input.BudgetAmounts[ProjectBudgetCategories.Reserve]);
        Assert.Equal(100m, detail.History.Last().ApprovedData!.Input.BudgetAmounts!["Standard"]);
        Assert.Equal(29.45m, detail.History.Last().ApprovedData!.Input.BudgetAmounts![ProjectBudgetCategories.Reserve]);
        Assert.False(detail.History.Last().ApprovedData!.CanEditBudget);
    }

    [Fact]
    public async Task SettlementDraftRoundTripPreservesIncompleteRowsAndSubmissionReturnsChineseValidation()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Authenticate(client);
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "admin", "系统管理员", "unused", UserRole.Administrator, true), default);
        var authorization = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(authorization with
        {
            Templates = authorization.Templates.Select(template => template.RoleCode == nameof(UserRole.Administrator)
                ? template with { Grants = template.Grants.Where(grant => !PermissionCodes.IsProjectApplicationBudget(grant.Permission)).ToArray() }
                : template).ToArray()
        }, authorization.Revision, default);
        const string path = "/api/project-applications";
        var view = (await client.GetFromJsonAsync<ProjectApplicationView>(path))!;
        var person = view.People.First().Username;
        var input = new ProjectApplicationInput(null, "客户", "结算草稿", null, new(2026, 12, 30), person, [person], "", false)
        {
            BudgetAmounts = null,
            SettlementLines = [new("设备款", Quantity: 2), new("")]
        };
        var forbidden = await client.PostAsJsonAsync(path, ApplicationRequest(input with { BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = 999m } }, 0));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var response = await client.PostAsJsonAsync(path, ApplicationRequest(input, 0));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var draft = (await response.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.False(draft.Data.CanViewBudget);
        Assert.Null(draft.Data.Input.BudgetAmounts);
        var detail = (await client.GetFromJsonAsync<ProjectApplicationDetail>($"{path}/{draft.Id}"))!;
        Assert.Equal(2, detail.Application.Data.Input.SettlementLines!.Count);
        Assert.Null(detail.Application.Data.Input.SettlementAmount);
        var invalid = await client.PutAsJsonAsync($"{path}/{draft.Id}", ApplicationRequest(input, draft.RowVersion, true));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var invalidJson = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
        Assert.Contains("请补齐项目结算第1行", invalidJson.RootElement.GetProperty("detail").GetString());
        var fraction = await client.PutAsJsonAsync($"{path}/{draft.Id}", ApplicationRequest(input with { SettlementLines = [new("设备款", Quantity: 1.5m, UnitPrice: 1)] }, draft.RowVersion));
        Assert.Equal(HttpStatusCode.BadRequest, fraction.StatusCode);
        using var fractionJson = JsonDocument.Parse(await fraction.Content.ReadAsStringAsync());
        Assert.Contains("整数", fractionJson.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task BudgetReadAndEditFollowCompanyAndApplicationAccessIncludingApprovalHistory()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        const string path = "/api/project-applications";
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var companies = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.Where(item => item.IsActive).ToArray();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var reviewer = new UserAccount(Guid.NewGuid(), "budget-reviewer", "预算审阅测试", "unused", UserRole.ProductionViewer, true,
            RoleCode: "budget-reviewer", CompanyId: company);
        await repository.CreateUserAsync(reviewer, default);
        var companyScope = $"company:{company:D}";
        AuthorizationGrant submit = new(PermissionCodes.ProjectApplicationSubmit, ["company"]);
        AuthorizationGrant approve = new(PermissionCodes.ProjectApplicationApprove, ["company"]);
        AuthorizationGrant view = new(PermissionCodes.ProjectApplicationBudgetView, [companyScope]);
        AuthorizationGrant edit = new(PermissionCodes.ProjectApplicationBudgetEdit, [companyScope]);
        var template = new AuthorizationTemplate(reviewer.Username, reviewer.DisplayName, "", [submit, view, edit]) { RoleCode = reviewer.EffectiveRoleCode };
        async Task ConfigureReviewer(params AuthorizationGrant[] grants)
        {
            var current = await repository.GetAuthorizationSettingsAsync(default);
            await repository.SaveAuthorizationSettingsAsync(current with
            {
                Templates = current.Templates.Where(item => item.Key != template.Key).Append(template with {
                    Grants = [new(PermissionCodes.ProjectView, ["company"]), .. grants] }).ToArray()
            }, current.Revision, default);
        }

        await ConfigureReviewer(submit, view, edit);
        Authenticate(client, reviewer.Username, nameof(UserRole.ProductionViewer));
        var options = (await client.GetFromJsonAsync<ProjectApplicationView>(path))!;
        var customer = options.Customers.First();
        var input = new ProjectApplicationInput(customer.Id, customer.Name, "立项预算授权测试", null, new(2026, 12, 30), reviewer.Username,
            [reviewer.Username], "", true) { Products = await SampleProducts(repository, company), BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = 42m } };
        Assert.True(options.CanViewBudget);
        Assert.True(options.CanEditBudget);
        Assert.False(options.RequiresBudget);
        var create = await client.PostAsJsonAsync(path, ApplicationRequest(input, 0, true));
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var application = (await create.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(42m, application.Data.Input.BudgetAmounts!["Standard"]);
        var detailPath = $"{path}/{application.Id}";

        await ConfigureReviewer(submit, view);
        var own = (await client.GetFromJsonAsync<ProjectApplicationDetail>(detailPath))!;
        Assert.True(own.Application.Data.CanViewBudget);
        Assert.False(own.Application.Data.CanEditBudget);
        Assert.Equal(42m, own.History.Single().Data.Input.BudgetAmounts!["Standard"]);
        var changedBudget = input with { BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = 1m } };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(detailPath, ApplicationRequest(changedBudget, application.RowVersion))).StatusCode);

        await ConfigureReviewer(submit);
        var unreadable = (await client.GetFromJsonAsync<ProjectApplicationDetail>(detailPath))!;
        Assert.False(unreadable.Application.Data.CanViewBudget);
        Assert.Null(unreadable.Application.Data.Input.BudgetAmounts);
        Assert.All(unreadable.History, entry => Assert.Null(entry.Data.Input.BudgetAmounts));
        var revise = await client.PutAsJsonAsync(detailPath, ApplicationRequest(input with { BudgetAmounts = null, Remarks = "只修改备注" }, application.RowVersion));
        Assert.Equal(HttpStatusCode.OK, revise.StatusCode);
        var revised = (await revise.Content.ReadFromJsonAsync<ProjectApplication>())!;

        Authenticate(client);
        var adminCreate = await client.PostAsJsonAsync(path, ApplicationRequest(input, 0, true));
        Assert.Equal(HttpStatusCode.OK, adminCreate.StatusCode);
        var adminApplication = (await adminCreate.Content.ReadFromJsonAsync<ProjectApplication>())!;
        var adminPath = $"{path}/{adminApplication.Id}";
        using (var crossCompany = new HttpRequestMessage(HttpMethod.Get, detailPath))
        {
            crossCompany.Headers.Add("X-Company-Id", companies.First(item => item.Id != company).Id.ToString());
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(crossCompany)).StatusCode);
        }

        await ConfigureReviewer(submit, view);
        Authenticate(client, reviewer.Username, nameof(UserRole.ProductionViewer));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(adminPath)).StatusCode);
        var list = (await client.GetFromJsonAsync<ProjectApplicationView>(path))!;
        Assert.Equal(revised.Id, Assert.Single(list.Applications).Id);
        Assert.Equal(42m, list.Applications[0].Data.Input.BudgetAmounts!["Standard"]);

        await ConfigureReviewer(submit, approve, view);
        var command = new ProjectApplicationApprovalInput(adminApplication.RowVersion, customer.Id, "P", 2, 1, "0301", null, "审批确认", changedBudget);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{adminPath}/approve", command)).StatusCode);
        var review = await client.PostAsJsonAsync($"{adminPath}/approve", command with { ProjectData = input with { BudgetAmounts = null } });
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        var approved = (await review.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.False(approved.Data.CanEditBudget);
        var history = (await client.GetFromJsonAsync<ProjectApplicationDetail>(adminPath))!.History.Last();
        Assert.Equal(42m, history.ApprovedData!.Input.BudgetAmounts!["Standard"]);
        Assert.False(history.ApprovedData.CanEditBudget);
        Assert.Equal(42m, history.Approval!.ProjectData!.BudgetAmounts!["Standard"]);

        await ConfigureReviewer(submit, approve);
        var hiddenHistory = (await client.GetFromJsonAsync<ProjectApplicationDetail>(adminPath))!.History.Last();
        Assert.Null(hiddenHistory.Data.Input.BudgetAmounts);
        Assert.Null(hiddenHistory.ApprovedData!.Input.BudgetAmounts);
        Assert.Null(hiddenHistory.Approval!.ProjectData!.BudgetAmounts);
    }

    [Fact]
    public async Task OnlyAuthorizedApplicantCanCompleteContractAfterSpecialInitiation()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First().Id;
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "admin", "计划管理", "unused", UserRole.Administrator, true, CompanyId: company), default);
        foreach (var name in new[] { "contract-owner", "contract-other" })
            await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), name, "销售助理", "unused", UserRole.ProductionViewer, true, RoleCode: "contract-test", CompanyId: company), default);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var template = new AuthorizationTemplate("contract-test", "立项补合同测试", "",
            [new(PermissionCodes.ProjectView, ["company"]), new(PermissionCodes.ProjectApplicationSubmit, ["company"])]) { RoleCode = "contract-test" };
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Append(template).ToArray() }, settings.Revision, default);
        var customer = (await repository.ListCustomersAsync(true, default)).First(x => x.IsActive && x.SourceSystem == "u9c");
        const string path = "/api/project-applications";
        Authenticate(client, "contract-owner", "ProductionViewer");
        var input = new ProjectApplicationInput(customer.Id, customer.Name, "特殊立项合同测试", null, new(2026, 12, 30), "contract-owner", ["contract-owner"], "提前准备", false)
            { Products = await SampleProducts(repository, company) };
        var normal = await client.PostAsJsonAsync(path, ApplicationRequest(input, 0, true));
        Assert.Equal(HttpStatusCode.BadRequest, normal.StatusCode);
        Assert.Contains("请填写合同编号和合同明细", (await normal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        var incomplete = new ProjectApplicationContract(" HT-01 ", "")
        {
            Groups = [new(new(" 第一组设备 ", "A", 1, "先准备"), [new("第一组配件", "A-1", 2, "")]),
                new(new("第二组设备", "B", 3, "合同附件B"), [new("第二组配件", "B-1", null, "待确认")])]
        };
        var draft = await client.PostAsJsonAsync(path, ApplicationRequest(input with { Contract = incomplete }, 0));
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        var draftValue = (await draft.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(input.ProjectName, draftValue.Data.Input.ProjectName);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"{path}/{draftValue.Id}", ApplicationRequest(input with { Contract = incomplete }, draftValue.RowVersion, true))).StatusCode);
        var missingProjectName = await client.PutAsJsonAsync($"{path}/{draftValue.Id}", ApplicationRequest(input with { IsSpecial = true, ProjectName = "", Contract = incomplete }, draftValue.RowVersion, true));
        Assert.Equal(HttpStatusCode.BadRequest, missingProjectName.StatusCode);
        Assert.Contains("项目名称", (await missingProjectName.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        var submitted = await client.PutAsJsonAsync($"{path}/{draftValue.Id}", ApplicationRequest(input with { IsSpecial = true, Contract = incomplete }, draftValue.RowVersion, true));
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var application = (await submitted.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(input.ProjectName, application.Data.Input.ProjectName);
        Assert.Equal("第一组设备", application.Data.Input.Contract!.Groups![0].Main.Name);
        var contractPath = $"{path}/{application.Id}/contract";
        var completedGroup = incomplete.Groups![1] with { Children = [new("第二组配件", "B-1", 4, "交付设备及技术文件")] };
        var completedContract = incomplete with { Number = "HT-01", Groups = [application.Data.Input.Contract.Groups![0], completedGroup] };
        var supplement = new SupplementProjectApplicationContractInput(application.RowVersion, completedContract);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(contractPath, supplement)).StatusCode);

        Authenticate(client);
        var approval = new ProjectApplicationApprovalInput(application.RowVersion, customer.Id, "P", 2, 1, "0301", null, "同意提前启动",
            application.Data.Input with { ProjectName = "审批确认的立项名称" });
        var response = await client.PostAsJsonAsync($"{path}/{application.Id}/approve", approval);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var approved = (await response.Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(ProjectApplicationService.PendingContract, approved.Status);
        Assert.Equal("HT-01", approved.Contract!.Number);
        Assert.NotNull(approved.ProjectId);
        var project = (await repository.FindProjectAsync(approved.ProjectId.Value, default))!;
        Assert.Equal("审批确认的立项名称", project.Name);
        Assert.Equal(1, project.Quantity);
        Assert.Single(await repository.ListProjectsAsync(default), item => item.SourceApplicationId == application.Id || item.RootProjectId == project.Id);
        var queryPath = $"{path}/projects/{approved.ProjectId}/contract";
        var pendingContract = (await client.GetFromJsonAsync<ProjectApplicationContractLookup>(queryPath))!;
        Assert.Equal(ProjectApplicationService.PendingContract, pendingContract.Status);
        Assert.Null(pendingContract.Contract!.Groups![1].Children[0].Quantity);
        var repeated = (await (await client.PostAsJsonAsync($"{path}/{application.Id}/approve", approval)).Content.ReadFromJsonAsync<ProjectApplication>())!;
        Assert.Equal(approved.ProjectId, repeated.ProjectId);
        supplement = supplement with { ExpectedRowVersion = approved.RowVersion };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(contractPath, supplement)).StatusCode);
        Authenticate(client, "contract-other", "ProductionViewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(contractPath, supplement)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(queryPath)).StatusCode);

        Authenticate(client, "contract-owner", "ProductionViewer");
        var detailPath = $"{path}/{application.Id}";
        Assert.True((await client.GetFromJsonAsync<ProjectApplicationDetail>(detailPath))!.CanSupplementContract);
        var fractionalGroup = completedGroup with { Main = completedGroup.Main with { Quantity = 1.5m } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(contractPath, supplement with { Contract = completedContract with { Groups = [completedContract.Groups![0], fractionalGroup] } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(contractPath, supplement with { Contract = incomplete })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(contractPath, supplement with { ExpectedRowVersion = application.RowVersion })).StatusCode);
        var revoked = template with { Grants = [] };
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Select(item => item.Key == template.Key ? revoked : item).ToArray() }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(contractPath, supplement)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(queryPath)).StatusCode);
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = settings.Templates.Select(item => item.Key == template.Key ? template : item).ToArray() }, settings.Revision, default);

        var legacySupplement = JsonSerializer.SerializeToNode(supplement, JsonSerializerOptions.Web)!;
        legacySupplement["contract"]!["primaryGroupIndex"] = 9;
        var saved = await client.PutAsJsonAsync(contractPath, legacySupplement);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var detail = (await client.GetFromJsonAsync<ProjectApplicationDetail>(detailPath))!;
        Assert.Equal(ProjectApplicationService.Approved, detail.Application.Status);
        Assert.Equal(approved.ProjectId, detail.Application.ProjectId);
        Assert.Equal(project.Name, (await repository.FindProjectAsync(project.Id, default))!.Name);
        Assert.Equal("HT-01", detail.Application.Contract!.Number);
        Assert.Equal(completedGroup.Children[0], detail.Application.Contract.Groups![1].Children[0]);
        Assert.False(detail.CanSupplementContract);
        Assert.Equal("", detail.History[0].Data.Input.Contract!.Details);
        Assert.Equal(completedGroup.Children[0], detail.History.Last().SupplementedContract!.Groups![1].Children[0]);
        var lookup = (await client.GetFromJsonAsync<ProjectApplicationContractLookup>(queryPath))!;
        Assert.Equal(approved.ProjectId, lookup.ProjectId);
        Assert.Equal(application.Id, lookup.ApplicationId);
        Assert.Equal(ProjectApplicationService.Approved, lookup.Status);
        Assert.Equal(2, lookup.Contract!.Groups!.Count);
        Assert.Equal(completedGroup.Children[0], lookup.Contract.Groups[1].Children[0]);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(contractPath, supplement)).StatusCode);
    }
}
