using System.Reflection;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class RolePermissionCatalogTests
{
    [Fact]
    public void EveryPermissionCode_IsPublishedThroughTheSystemModuleDirectory()
    {
        var declaredCodes = typeof(PermissionCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && !field.IsInitOnly && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .OrderBy(code => code, StringComparer.Ordinal)
            .ToArray();
        var publishedCodes = RolePermissionCatalog.Permissions
            .Select(permission => permission.Code)
            .OrderBy(code => code, StringComparer.Ordinal)
            .ToArray();

        Assert.All(declaredCodes, code => Assert.Contains(code, publishedCodes));
        Assert.Equal(publishedCodes.Length, publishedCodes.Distinct().Count());
        Assert.All(RolePermissionCatalog.Permissions.SelectMany(item => item.Dependencies), code => Assert.Contains(code, publishedCodes));
        Assert.All(RolePermissionCatalog.Permissions, permission => Assert.False(string.IsNullOrWhiteSpace(permission.Module)));
    }

    [Fact]
    public void InitialRoles_ContainConfirmedBusinessRolesWithLeastPrivilegeDefaults()
    {
        Assert.Equal(35, RolePermissionCatalog.Roles.Count);
        Assert.Contains(RolePermissionCatalog.Roles, role => role.RoleCode == "CompanyExecutive" && role.Name == "公司高管");
        Assert.Contains(RolePermissionCatalog.Roles, role => role.RoleCode == "StandardizationAssistant" && role.Name == "标准化助理");
        var standardAssistant = RolePermissionCatalog.InitialPermissions("StandardizationAssistant", UserRole.Engineer);
        Assert.Contains(PermissionCodes.StandardLibraryManage, standardAssistant);
        Assert.Contains(PermissionCodes.MaterialView, standardAssistant);
        Assert.DoesNotContain(PermissionCodes.StorageSettingsManage, standardAssistant);
        Assert.Equal(RolePermissionCatalog.Roles.Count, RolePermissionCatalog.Roles.Select(role => role.RoleCode).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(RolePermissionCatalog.Roles, role => role.Name == "机械工程师" && role.IsSystem);
        Assert.Contains(RolePermissionCatalog.Roles, role => role.Name == "标准化主管" && role.IsSystem);
        Assert.Contains(RolePermissionCatalog.Roles, role => role.Name == "生产物料员" && role.IsSystem);
        Assert.Contains(RolePermissionCatalog.Roles, role => role.RoleCode == "platform_admin" && role.Name == "平台管理员" && role.IsSystem);
        Assert.Contains(RolePermissionCatalog.Roles, role => role.RoleCode == "developer" && role.Name == "开发者" && role.IsSystemAdministrator);
        Assert.Contains(RolePermissionCatalog.Roles, role => role.RoleCode == "DrawingReviewer" && role.Name == "审图员" && role.IsSystem);

        var drawingReviewer = RolePermissionCatalog.InitialPermissions("DrawingReviewer", UserRole.ProcessReviewer);
        Assert.Contains(PermissionCodes.DrawingReviewDecide, drawingReviewer);
        Assert.Contains(PermissionCodes.DrawingReviewAnnotate, drawingReviewer);
        Assert.Contains(PermissionCodes.ProjectContentView, drawingReviewer);
        Assert.DoesNotContain(PermissionCodes.DrawingReviewSubmit, drawingReviewer);
        Assert.DoesNotContain(PermissionCodes.ApprovalDecide, drawingReviewer);

        Assert.Contains(RolePermissionCatalog.Roles, role => role.RoleCode == "SalesAssistant" && role.Name == "销售助理");
        Assert.Contains(RolePermissionCatalog.Roles, role => role.RoleCode == "PresalesEngineer" && role.Name == "售前工程师");
        Assert.Contains(RolePermissionCatalog.Roles, role => role.RoleCode == "SalesManager" && role.Name == "销售经理");
        Assert.Contains(PermissionCodes.ProjectBudgetView, RolePermissionCatalog.InitialPermissions("SalesAssistant", UserRole.ProductionViewer));
        var finance = RolePermissionCatalog.InitialPermissions("Finance", UserRole.ProductionViewer);
        Assert.Contains(PermissionCodes.ProjectBudgetActualEdit, finance);
        Assert.DoesNotContain(PermissionCodes.ProjectBudgetEdit, finance);
        Assert.DoesNotContain(PermissionCodes.ProjectBudgetActualEdit, RolePermissionCatalog.InitialPermissions("PlanningManager", UserRole.PlanningManager));
        var mechanical = RolePermissionCatalog.InitialPermissions(UserRole.Engineer.ToString(), UserRole.Engineer);
        Assert.Contains(PermissionCodes.DrawingReviewSubmit, mechanical);
        Assert.Contains(PermissionCodes.DrawingReviewAnnotate, mechanical);
        Assert.Contains(PermissionCodes.DocumentEdit, mechanical);
        Assert.Contains(PermissionCodes.BomEdit, mechanical);
        Assert.Contains(PermissionCodes.MaterialView, mechanical);
        Assert.Contains(PermissionCodes.MaterialApply, mechanical);
        Assert.DoesNotContain(PermissionCodes.MaterialManage, mechanical);

        var standardizationEngineer = RolePermissionCatalog.InitialPermissions(UserRole.ProcessReviewer.ToString(), UserRole.ProcessReviewer);
        Assert.Contains(PermissionCodes.MaterialView, standardizationEngineer);
        Assert.Contains(PermissionCodes.MaterialManage, standardizationEngineer);

        var standardizationSupervisor = RolePermissionCatalog.InitialPermissions(UserRole.Approver.ToString(), UserRole.Approver);
        Assert.Contains(PermissionCodes.ApprovalDecide, standardizationSupervisor);
        Assert.Contains(PermissionCodes.MaterialView, standardizationSupervisor);
        Assert.Contains(PermissionCodes.MaterialManage, standardizationSupervisor);
        Assert.DoesNotContain(PermissionCodes.DocumentEdit, standardizationSupervisor);
        Assert.DoesNotContain(PermissionCodes.BomEdit, standardizationSupervisor);

        var productionMaterialHandler = RolePermissionCatalog.InitialPermissions(UserRole.ProductionViewer.ToString(), UserRole.ProductionViewer);
        Assert.Contains(PermissionCodes.ProjectContentView, productionMaterialHandler);
        Assert.DoesNotContain(PermissionCodes.DocumentEdit, productionMaterialHandler);
        Assert.DoesNotContain(PermissionCodes.BomEdit, productionMaterialHandler);

        var procurementManager = RolePermissionCatalog.InitialPermissions("ProcurementManager", UserRole.Approver);
        Assert.DoesNotContain(PermissionCodes.MaterialView, procurementManager);
        Assert.DoesNotContain(PermissionCodes.MaterialManage, procurementManager);

        var platformAdministrator = RolePermissionCatalog.InitialPermissions("platform_admin", UserRole.PlatformAdministrator);
        Assert.Contains(PermissionCodes.OrganizationSettingsManage, platformAdministrator);
        Assert.DoesNotContain(PermissionCodes.ProjectView, platformAdministrator);

        var developer = RolePermissionCatalog.InitialPermissions("developer", UserRole.Administrator);
        Assert.NotEmpty(developer);
        Assert.All(developer, code => Assert.Contains(RolePermissionCatalog.Permissions, permission => permission.Code == code));
    }

    [Theory]
    [InlineData(PermissionCodes.ProductionStatusView, true)]
    [InlineData(PermissionCodes.ProductionFlowControl, false)]
    [InlineData(PermissionCodes.ProductionExecute, false)]
    [InlineData(PermissionCodes.ProjectBudgetReserve, false)]
    [InlineData("document.view", true)]
    [InlineData("release.view", true)]
    [InlineData(PurchaseAnalysisPermissions.View, true)]
    [InlineData(PurchaseAnalysisPermissions.Export, false)]
    [InlineData(AiPermissions.Chat, false)]
    [InlineData(AiPermissions.Business, true)]
    [InlineData(AiPermissions.Cloud, false)]
    [InlineData(AiPermissions.Web, false)]
    public void ReadOnlyMetadataReflectsBusinessOperations(string code, bool expected)
    {
        var permission = Assert.Single(RolePermissionCatalog.Permissions, entry => entry.Code == code);
        Assert.Equal(expected, permission.IsReadOnly);
        var json = JsonSerializer.SerializeToElement(permission, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(expected, json.GetProperty("isReadOnly").GetBoolean());
    }

    [Fact]
    public void StandaloneProductionStatusDoesNotBecomeDependencyOfExistingProductionOperations()
    {
        var directory = RolePermissionCatalog.Permissions.ToDictionary(permission => permission.Code);
        Assert.Equal([PermissionCodes.ProjectContentView], directory[PermissionCodes.ProductionFlowControl].Dependencies);
        Assert.Empty(directory[PermissionCodes.ProductionExecute].Dependencies);
        Assert.Empty(directory[PermissionCodes.ProductionAssign].Dependencies);
    }

    [Fact]
    public void Normalize_MaterialManageImpliesMaterialView()
    {
        var normalized = RolePermissionCatalog.Normalize(UserRole.Engineer, [PermissionCodes.MaterialManage]);

        Assert.Contains(PermissionCodes.MaterialManage, normalized);
        Assert.Contains(PermissionCodes.MaterialApply, normalized);
        Assert.Contains(PermissionCodes.MaterialView, normalized);
    }

    [Theory]
    [InlineData(PermissionCodes.DocumentRecycle)]
    [InlineData(PermissionCodes.ProductionDrawingManage)]
    [InlineData(PermissionCodes.ApprovalEmergencySubstitute)]
    public void Normalize_ProjectOperationIncludesRequiredReadPermissions(string permission)
    {
        var normalized = RolePermissionCatalog.Normalize(UserRole.ProductionViewer, [permission]);

        Assert.Contains(FunctionPermissionCatalog.SchemaMarker, normalized);
        Assert.Contains(permission, normalized);
        Assert.Contains(PermissionCodes.ProjectView, normalized);
        Assert.Contains(PermissionCodes.ProjectContentView, normalized);
        Assert.True(normalized.SetEquals(RolePermissionCatalog.Normalize(UserRole.ProductionViewer, normalized)));
    }
}
