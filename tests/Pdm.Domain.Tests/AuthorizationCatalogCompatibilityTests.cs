using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class AuthorizationCatalogCompatibilityTests
{
    private const string View = "bom.electrical.row.view";
    private const string Import = "bom.electrical.row.import";
    private const string Missing = "compatibility.missing.permission";
    private const string AllowedReason = "授权允许；执行时仍须满足目录、锁定及流程状态条件";
    private const string NoGrant = "未在当前项目范围内获得此权限";
    private const string MissingDependency = "缺少当前项目范围内的前置查看或功能权限";
    private static readonly Guid Company = Guid.NewGuid();
    private static readonly OrganizationDirectory Directory = new([], [], [], [], []);

    private static AuthorizationPolicy.Context Context()
    {
        var actor = new UserAccount(Guid.NewGuid(), "worker", "测试人员", "unused", UserRole.Engineer,
            true, RoleCode: "custom-designer", CompanyId: Company);
        var project = new Project(Guid.NewGuid(), "TEST", "权限验证", "owner", "vault", "release", true)
            { OrganizationId = Company };
        return new(actor, project, project, Directory);
    }

    private static AuthorizationTemplate Template(string key, string name, params string[] actions) =>
        new(key, name, "", actions.Select(code => new AuthorizationGrant(code, ["company"])).ToArray());

    private static AuthorizationSettings Settings(params AuthorizationTemplate[] templates) =>
        new(1, templates, [], ProjectPermissionPositions.BuiltIn, DateTimeOffset.UtcNow);

    private static AuthorizationAssignment ForProject(AuthorizationPolicy.Context context, string template) =>
        new(Guid.NewGuid(), context.User.Username, template, Company, "project", context.Project.Id);

    private static void Check(AuthorizationSettings settings, AuthorizationPolicy.Context context, string code,
        bool allowed, string reason, params string[] sources)
    {
        var all = AuthorizationPolicy.Decisions(settings, context);
        Assert.Equal(RolePermissionCatalog.Permissions.Select(p => p.Code), all.Select(d => d.Permission));
        var batch = Assert.Single(all, d => d.Permission == code);
        var direct = AuthorizationPolicy.Decide(settings, context, code);
        foreach (var result in new[] { batch, direct })
        {
            Assert.Equal(code, result.Permission);
            Assert.Equal(allowed, result.Allowed);
            Assert.Equal(reason, result.Reason);
            Assert.Equal(sources, result.Sources.ToArray());
        }
    }

    [Fact]
    public void IndexPreservesEveryDefinitionByReferenceAndUsesExactOrdinalCodes()
    {
        var catalog = RolePermissionCatalog.Permissions;
        var index = RolePermissionCatalog.ByCode;
        Assert.Equal(catalog.Select(p => p.Code).Order(StringComparer.Ordinal), index.Keys.Order(StringComparer.Ordinal));
        foreach (var definition in catalog)
        {
            Assert.Same(definition, index[definition.Code]);
            Assert.Same(definition, RolePermissionCatalog.Find(definition.Code));
            var alternate = definition.Code.ToUpperInvariant();
            if (alternate == definition.Code) alternate = definition.Code.ToLowerInvariant();
            // Match the previous lookup even if a future catalog contains two codes that differ only by case.
            var expected = catalog.FirstOrDefault(p => p.Code == alternate);
            Assert.Same(expected, RolePermissionCatalog.Find(alternate));
            Assert.Equal(expected is not null, index.TryGetValue(alternate, out var indexed));
            Assert.Same(expected, indexed);
        }
        Assert.Null(RolePermissionCatalog.Find(null));
        foreach (var absent in new[] { Missing, "", " ", " " + View, View + " ", View.ToUpperInvariant() })
        {
            Assert.False(index.ContainsKey(absent));
            Assert.Null(RolePermissionCatalog.Find(absent));
        }
    }

    [Fact]
    public void ProjectGrantSourcesKeepFirstOccurrenceOrderAndDistinguishRoleFromAssignment()
    {
        var context = Context();
        var assigned = Template("assigned-b", "乙组", View);
        var automatic = Template("designer", "乙组", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, View)
            with { RoleCode = context.User.EffectiveRoleCode };
        var duplicate = Template("other-b", "乙组", View);
        var last = Template("assigned-a", "甲组", View);
        var settings = Settings(assigned, automatic, duplicate, last) with
        {
            Assignments = [ForProject(context, last.Key), ForProject(context, duplicate.Key), ForProject(context, assigned.Key)]
        };
        Check(settings, context, View, true, AllowedReason, "乙组（指定范围授权）", "乙组（公司岗位）", "甲组（指定范围授权）");
        var withoutRole = settings with
        {
            Templates = [assigned, automatic with { Grants = automatic.Grants.Where(g => g.Permission != View).ToArray() }, duplicate, last]
        };
        Check(withoutRole, context, View, true, AllowedReason, "乙组（指定范围授权）", "甲组（指定范围授权）");
    }

    [Fact]
    public void ProjectAssignmentCannotLeakAcrossProjectsCompaniesOrRevocation()
    {
        var context = Context();
        var access = Template("project", "本项目", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, View);
        var settings = Settings(access) with { Assignments = [ForProject(context, access.Key)] };
        Check(settings, context, View, true, AllowedReason, "本项目（指定范围授权）");
        var sibling = context.Project with { Id = Guid.NewGuid() };
        Check(settings, context with { Project = sibling, Root = sibling }, View, false, NoGrant);
        var moved = context.Project with { OrganizationId = Guid.NewGuid() };
        Check(settings, context with { Project = moved, Root = moved }, View, false, NoGrant);
        Check(settings with { Assignments = [] }, context, View, false, NoGrant);
        Check(settings with { Templates = [access with { IsActive = false }] }, context, View, false, NoGrant);
        Check(settings, context with { User = context.User with { IsActive = false } }, View, false, "账号已停用");
        Check(settings, context, View, true, AllowedReason, "本项目（指定范围授权）");
    }

    [Fact]
    public void BomImportRetainsItsSourceWhenAnyRequiredRowOperationIsRevoked()
    {
        var context = Context();
        string[] operations = ["bom.electrical.row.create", "bom.electrical.row.update", "bom.electrical.row.delete"];
        var role = Template("designer", "电气设计", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            View, Import, operations[0], operations[1], operations[2]) with { RoleCode = context.User.EffectiveRoleCode };
        Check(Settings(role), context, Import, true, AllowedReason, "电气设计（公司岗位）");
        foreach (var removed in operations)
        {
            var settings = Settings(role with { Grants = role.Grants.Where(g => g.Permission != removed).ToArray() });
            Check(settings, context, Import, false, MissingDependency, "电气设计（公司岗位）");
            Check(settings, context, removed, false, NoGrant);
            Check(settings, context, View, true, AllowedReason, "电气设计（公司岗位）");
        }
    }

    [Fact]
    public void UnregisteredAndWrongCaseGrantsDoNotAuthorizeKnownOperations()
    {
        var context = Context();
        var role = Template("designer", "电气设计", PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            Missing, View.ToUpperInvariant()) with { RoleCode = context.User.EffectiveRoleCode };
        var settings = Settings(role);
        Check(settings, context, View, false, NoGrant);
        foreach (var code in new[] { Missing, View.ToUpperInvariant() })
        {
            var decision = AuthorizationPolicy.Decide(settings, context, code);
            Assert.False(decision.Allowed);
            Assert.Equal("未注册的权限", decision.Reason);
            Assert.Empty(decision.Sources);
        }
    }
}
