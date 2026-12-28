using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ProductionBatchControlApiTests
{
    [Fact]
    public async Task BatchEndpointUsesActualProjectAuthorityAndRechecksRevocationAndReplay()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var store = factory.Services.GetRequiredService<IProductionTrackingStore>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var actor = "batch-api-" + Guid.NewGuid().ToString("N");
        var roleCode = actor + "-role";
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        AuthorizationTemplate Template(string key, params string[] permissions)
        {
            var codes = new HashSet<string>(permissions);
            var pending = new Queue<string>(codes);
            while (pending.TryDequeue(out var code))
                foreach (var dependency in RolePermissionCatalog.Permissions.Single(permission => permission.Code == code).Dependencies)
                    if (codes.Add(dependency)) pending.Enqueue(dependency);
            return new(key, "批量控制接口验收", "隔离授权", codes.Select(code => new AuthorizationGrant(code, ["company"])).ToArray());
        }
        var viewer = Template(roleCode, PermissionCodes.ProjectContentView) with { RoleCode = roleCode };
        var controller = Template(actor + "-control", PermissionCodes.ProductionFlowControl, PermissionCodes.ProductionAssign) with { ProjectAssignable = true };
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [.. settings.Templates, viewer, controller] }, settings.Revision, default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "批量验收人员", "unused", UserRole.Engineer, true, RoleCode: roleCode, CompanyId: company), default);
        var service = new ProductionTrackingService(repository, store, TimeProvider.System, new ProductionDrawingService(repository));
        async Task<ProductionTrackingRecord> Seed(string suffix)
        {
            var project = await ApiTestAuthorization.CreateProjectAsync(repository, new("BATCH-API-" + suffix + Guid.NewGuid().ToString("N"), "批量授权验收", "admin", "vault", "release"), "admin", default);
            var boms = Enumerable.Range(1, 2).Select(i => new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, i,
                "BATCH-API-" + i, "验收件", 10, "件", "钢", "MODEL-" + i, "B", true)).ToArray();
            var package = new ReleasePackage(Guid.NewGuid(), project.Id, "BATCH-API-RP", ReleasePackageState.Published,
                null, "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release")
            { Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = boms, SelectedBomItemIds = boms.Select(item => item.Id).ToArray() };
            await repository.CreateReleasePackageAsync(package, default);
            var record = await service.ReceiveAsync(package.Id, Guid.NewGuid(), "admin", UserRole.Administrator, default);
            return await service.BatchAllocateAsync(package.Id, new(record.State.Lines.Select(line => line.Id).ToArray(),
                "Self", null, null, null, "模拟分配", Guid.NewGuid(), record.RowVersion), "admin", UserRole.Administrator, default);
        }
        var first = await Seed("A");
        var second = await Seed("B");
        var catalog = await store.ScanCatalogAsync(company, default);
        Assert.True(await store.SaveScanCatalogAsync(catalog with { FlowMode = "DepartmentHandover" }, catalog.RowVersion, default));
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, actor), new Claim(ClaimTypes.Role, UserRole.Engineer.ToString())], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        string Path(ProductionTrackingRecord record) => $"/api/production-tracking/releases/{record.State.ReleasePackageId}";
        BatchProductionControl Input(ProductionTrackingRecord record, string kind = "Pause") => new(kind,
            record.State.Lots.Select(lot => new ProductionControlItem(lot.Id, "Assigned", 2)).ToArray(), "核实实物后批量控制", Guid.NewGuid(), record.RowVersion);
        var request = Input(first);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/batch-controls", request)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(first) + "/batch-control-actions")).StatusCode);
        var single = new RecordProductionMovement(first.State.Lots[0].Id, "TaskCancelled", 1, Guid.NewGuid(), "取消测试任务", SourceKind: "Assigned");
        var unassigned = new CancelUnassignedProductionDemand(first.State.Lines[0].Id, 1, "核对后取消需求", Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/movements", single)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/cancel-unassigned-demand", unassigned)).StatusCode);
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), actor, controller.Key, company, "project", first.State.ProjectId);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Assignments = [.. settings.Assignments, assignment] }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Path(first)}?projectId={second.State.ProjectId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{Path(second)}?projectId={first.State.ProjectId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(first) + "/external-suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(first) + "?download=true")).StatusCode);
        var actions = (await client.GetFromJsonAsync<ProductionScanContext>(Path(first) + "/batch-control-actions"))!;
        Assert.True(actions.CanControl);
        Assert.Contains(actions.Actions, action => action.Kind == "Pause");
        Assert.True((await client.GetFromJsonAsync<ProductionScanContext>(Path(first) + "/actions"))!.CanCancelUnassignedDemand);
        Assert.All(actions.Actions, action => Assert.Contains(action.Kind, new[] { "Pause", "Resume", "TaskCancelled", "Cancelled" }));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/movements",
            single with { Kind = "ProductionReceived", RequestId = Guid.NewGuid() })).StatusCode);
        using var conflictingKind = new StringContent(
            $$"""{"lotId":"{{single.LotId}}","kind":"Pause","Kind":"ProductionReceived","quantity":1,"requestId":"{{Guid.NewGuid()}}","note":"核对重复字段"}""",
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(Path(first) + "/movements", conflictingKind)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/movements",
            single with { Kind = "StageScrap", RequestId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Path(first) + "/delivery",
            new { lineId = first.State.Lines[0].Id, priority = "Urgent", requestId = Guid.NewGuid() })).StatusCode);
        var noVersion = await client.PostAsJsonAsync(Path(first) + "/batch-controls", new { request.Kind, request.Items, request.Reason, request.RequestId });
        Assert.Equal(HttpStatusCode.BadRequest, noVersion.StatusCode);
        var invalid = request with { Items = [request.Items[0], request.Items[1] with { Quantity = 11 }] };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Path(first) + "/batch-controls", invalid)).StatusCode);
        Assert.Equal(first.RowVersion, (await store.FindAsync(first.State.ReleasePackageId, default))!.RowVersion);
        var response = await client.PostAsJsonAsync(Path(first) + "/batch-controls", request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var saved = (await response.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!;
        Assert.Equal(first.RowVersion + 1, saved.RowVersion);
        Assert.Equal(2, saved.State.Movements.Count(movement => movement.RequestId == request.RequestId));
        Assert.Equal(saved.RowVersion, (await (await client.PostAsJsonAsync(Path(first) + "/batch-controls", request)).Content.ReadFromJsonAsync<ProductionTrackingRecord>())!.RowVersion);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Path(first) + "/batch-controls", request with { Reason = "更改说明" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Path(first) + "/batch-controls", request with { Kind = "Resume", RequestId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(second) + "/batch-control-actions")).StatusCode);
        var secondInput = Input(second);
        // 伪造正文 projectId 也不能把 A 的编辑授权用于 B。
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(second) + "/batch-controls", new
        { secondInput.Kind, secondInput.Items, secondInput.Reason, secondInput.RequestId, secondInput.ExpectedRowVersion, projectId = first.State.ProjectId })).StatusCode);
        var lot = saved.State.Lots[0];
        var taskResponse = await client.PostAsJsonAsync(Path(first) + "/movements", single with { LotId = lot.Id });
        Assert.True(taskResponse.IsSuccessStatusCode, await taskResponse.Content.ReadAsStringAsync());
        var cancelResponse = await client.PostAsJsonAsync(Path(first) + "/cancel-unassigned-demand", unassigned with { LineId = lot.LineId });
        Assert.True(cancelResponse.IsSuccessStatusCode, await cancelResponse.Content.ReadAsStringAsync());
        saved = (await cancelResponse.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!;
        var pauseOnly = Template(controller.Key, PermissionCodes.ProductionFlowControl) with { ProjectAssignable = true };
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        { Templates = settings.Templates.Select(template => template.Key == controller.Key ? pauseOnly : template).ToArray() }, settings.Revision, default);
        actions = (await client.GetFromJsonAsync<ProductionScanContext>(Path(first) + "/batch-control-actions"))!;
        Assert.Contains(actions.Actions, action => action.Kind == "Pause");
        Assert.DoesNotContain(actions.Actions, action => action.Kind is "TaskCancelled" or "Cancelled");
        Assert.False(actions.CanCancelUnassignedDemand);
        Assert.Contains("分配非标件自制与外协", actions.ControlCancellationHint);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/batch-controls", Input(saved, "Cancelled"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/movements", single)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/cancel-unassigned-demand", unassigned)).StatusCode);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Assignments = settings.Assignments.Where(item => item.Id != assignment.Id).ToArray() }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/batch-controls", request)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(first) + "/batch-control-actions")).StatusCode);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Assignments = [.. settings.Assignments, assignment] }, settings.Revision, default);
        // 用同一实物批次验证三项独立授权，不能借用项目或批次权限取消整包。
        Task<HttpResponseMessage> Preview(ProductionTrackingRecord item, string action) =>
            client.PostAsJsonAsync(Path(item) + "/control-preview", new { action });
        Task<HttpResponseMessage> Submit(ProductionTrackingRecord item, ControlProductionPackage command) =>
            client.PostAsJsonAsync(Path(item) + "/control", command);
        async Task GrantOnly(string permission)
        {
            var replacement = Template(controller.Key, permission) with { ProjectAssignable = true };
            settings = await repository.SaveAuthorizationSettingsAsync(settings with
            { Templates = settings.Templates.Select(t => t.Key == controller.Key ? replacement : t).ToArray() }, settings.Revision, default);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await Preview(first, "Offline")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Preview(first, "Cancel")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Preview(first, "Pause")).StatusCode);
        await GrantOnly(PermissionCodes.ProductionTrackingManage);
        Assert.Equal(HttpStatusCode.Forbidden, (await Preview(first, "Pause")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Preview(second, "Offline")).StatusCode);
        var preview = await Preview(first, "Offline");
        Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        var impact = (await preview.Content.ReadFromJsonAsync<ProductionPackageImpact>())!;
        var offline = new ControlProductionPackage("Offline", impact.RowVersion, Guid.NewGuid(), "外部登记", "现场已核实");
        Assert.Equal(HttpStatusCode.Forbidden, (await Submit(second, offline)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Submit(first, offline with { Action = "Cancel" })).StatusCode);
        var closed = await Submit(first, offline);
        Assert.True(closed.IsSuccessStatusCode, await closed.Content.ReadAsStringAsync());
        var record = (await closed.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!;
        Assert.Equal("Offline", record.State.FlowStatus);
        Assert.Equal(HttpStatusCode.OK, (await Submit(first, offline)).StatusCode);
        var reopen = new ControlProductionPackage("Reopen", record.RowVersion, Guid.NewGuid(), "重新纳入");
        var opened = (await (await Submit(first, reopen)).Content.ReadFromJsonAsync<ProductionTrackingRecord>())!;
        Assert.Equal("Active", opened.State.FlowStatus);
        await GrantOnly(PermissionCodes.ProductionPackageCancel);
        Assert.Equal(HttpStatusCode.Forbidden, (await Submit(first, offline)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Preview(first, "Cancel")).StatusCode);
        var cancel = new ControlProductionPackage("Cancel", opened.RowVersion, Guid.NewGuid(), "取消剩余需求", "已核实处置");
        Assert.Equal(HttpStatusCode.OK, (await Submit(first, cancel)).StatusCode);
        var assignmentOnly = Template(controller.Key, ProjectCenterPermissions.Write, PermissionCodes.ProductionAssign) with { ProjectAssignable = true };
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        { Templates = settings.Templates.Select(template => template.Key == controller.Key ? assignmentOnly : template).ToArray() }, settings.Revision, default);
        catalog = await store.ScanCatalogAsync(company, default);
        Assert.True(await store.SaveScanCatalogAsync(catalog with { ControlRoleCodes = [roleCode] }, catalog.RowVersion, default));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path(first) + "/batch-controls", request)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(first) + "/batch-control-actions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Submit(first, cancel)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Submit(first, cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Path(first) + "/batch-controls", request)).StatusCode);
        Assert.Equal(second.RowVersion, (await store.FindAsync(second.State.ReleasePackageId, default))!.RowVersion);
    }
}
