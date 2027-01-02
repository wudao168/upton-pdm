using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IPdmRepository
{
    private readonly string connectionString;
    private readonly bool retryTransientAuditWrites;
    private readonly int archiveAuditCommandTimeoutSeconds;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<MySqlPdmRepository>? logger;
    private readonly IDataProtectionProvider? countProtection;
    private readonly string countCacheDirectory;
    private readonly int countParallelism;
    private readonly IProjectContactInformationRepository? projectContacts;
    public Task<ProjectContactInformation?> FindProjectContactInformationAsync(Guid projectId, CancellationToken ct) =>
        projectContacts?.FindAsync(projectId, ct) ?? Task.FromResult<ProjectContactInformation?>(null);
    public async Task<IReadOnlyDictionary<Guid, ProjectContactInformation>> FindProjectContactsAsync(
        IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        if (projectContacts is null) return new Dictionary<Guid, ProjectContactInformation>();
        return await projectContacts.FindManyAsync(projectIds, ct);
    }
    private readonly JsonSerializerOptions jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly MySqlProjectFileRepository? projectFileRepository;

    public MySqlPdmRepository(IOptions<PdmDatabaseOptions> options, TimeProvider timeProvider, IProjectContactInformationRepository? projectContacts = null,
        ILogger<MySqlPdmRepository>? logger = null, MySqlProjectFileRepository? projectFileRepository = null,
        IDataProtectionProvider? countProtection = null)
    {
        this.projectFileRepository = projectFileRepository;
        connectionString = options.Value.ConnectionString;
        retryTransientAuditWrites = options.Value.RetryTransientAuditWrites;
        archiveAuditCommandTimeoutSeconds = Math.Clamp(options.Value.ArchiveAuditCommandTimeoutSeconds, 1, 600);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("PLM MySQL连接字符串未配置。 ");
        }

        this.timeProvider = timeProvider;
        this.projectContacts = projectContacts;
        this.logger = logger;
        this.countProtection = countProtection;
        countCacheDirectory = options.Value.ProjectCountCacheDirectory;
        countParallelism = Math.Clamp(options.Value.ProjectCountSnapshotParallelism, 1, MaxSnapshotReaders);
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public async Task<IReadOnlyList<Project>> ListProjectsAsync(CancellationToken cancellationToken)
        => await ReadProjectsAsync(null, cancellationToken);

    public Task<IReadOnlyList<Project>> ListProjectHeadersAsync(CancellationToken ct) => ReadProjectsAsync(null, ct, includeStatistics: false);
    public Task<IReadOnlyList<Project>> ListProjectFamilyHeadersAsync(Guid rootId, CancellationToken ct) =>
        ReadProjectsAsync(null, ct, includeStatistics: false, familyRootId: rootId);

    // 项目选单与项目导航使用相同的资源授权。销售、售前范围从已配置的适用关系读取。
    public Task<IReadOnlyList<Project>> ListProjectHeadersForUserAsync(string actor, UserRole role, CancellationToken ct)
        => ListProjectNavigationForUserAsync(actor, role, ct);

    private async Task<IReadOnlyList<Project>> ReadProjectsAsync(Guid? projectId, CancellationToken cancellationToken, bool includeStatistics = true,
        IReadOnlyCollection<Guid>? projectIds = null, Guid? familyRootId = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var idsCondition = projectIds is null ? "" : " AND p.id IN @ProjectIds";
        var familyCondition = familyRootId is null ? "" : " AND (p.id=@FamilyRootId OR p.root_project_id=@FamilyRootId OR p.parent_project_id=@FamilyRootId)";
        var rows = await connection.QueryAsync<ProjectRow>(new CommandDefinition(
            $"""
            SELECT p.id,p.code,p.name,p.project_alias,p.organization_id,o.name organization_name,p.project_type_code,
                   p.equipment_type_code,p.customer_code,p.customer_name,p.customer_project_sequence,p.device_model,
                   p.signed_date,p.is_special_initiation,p.source_application_id,p.source_application_number,p.delivery_date,p.historical_updated_date,p.historical_remarks,p.quantity,p.parent_project_id,p.root_project_id,p.child_sequence,p.bom_item_category_code,
                   p.owner,p.vault_location,p.release_location,p.is_active,p.created_at,
                   COALESCE(p.execution_unit_id,root.execution_unit_id) execution_unit_id,execution_unit.name execution_unit_name
             FROM project p
             LEFT JOIN project_organization o ON o.id=p.organization_id
             LEFT JOIN project root ON root.id=COALESCE(p.root_project_id,p.id)
             LEFT JOIN organization_unit execution_unit ON execution_unit.id=COALESCE(p.execution_unit_id,root.execution_unit_id)
            WHERE (@ActiveCompanyId IS NULL OR p.organization_id=@ActiveCompanyId) AND (@ProjectId IS NULL OR p.id=@ProjectId){idsCondition}{familyCondition}
            ORDER BY root.code,p.code
            """,
            new { ActiveCompanyId = TenantContext.CompanyId, ProjectId = projectId, ProjectIds = projectIds, FamilyRootId = familyRootId },
            cancellationToken: cancellationToken));
        return await MapProjectsAsync(connection, null, rows, cancellationToken, includeStatistics, projectId is null && projectIds is null && familyRootId is null);
    }

    public Task<IReadOnlyList<Project>> ListProjectsForUserAsync(string actor, UserRole role, CancellationToken cancellationToken) =>
        ReadProjectsForUserAsync(actor, role, true, cancellationToken);

    public Task<IReadOnlyList<Project>> ListProjectNavigationForUserAsync(string actor, UserRole role, CancellationToken ct) =>
        ReadProjectsForUserAsync(actor, role, false, ct);

    private async Task<IReadOnlyList<Project>> ReadProjectsForUserAsync(string actor, UserRole role, bool includeStatistics, CancellationToken cancellationToken)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        if (!await HasUserPermissionAsync(actor, role, PermissionCodes.ProjectView, cancellationToken)) return [];
        var accessMs = timer.ElapsedMilliseconds;
        var projects = await ReadProjectsAsync(null, cancellationToken, includeStatistics);
        var dataMs = timer.ElapsedMilliseconds;
        var visible = ProjectListOrder.Sort(await ApplyCapabilitiesAsync(projects, actor, cancellationToken));
        var totalMs = timer.ElapsedMilliseconds;
        if (totalMs >= 1000)
            logger?.LogWarning("项目列表耗时 {TotalMs}ms，共 {Count} 项，含统计 {Statistics}，入口 {AccessMs}ms，读取 {ReadMs}ms，权限及排序 {GrantMs}ms。",
                totalMs, projects.Count, includeStatistics, accessMs, dataMs - accessMs, totalMs - dataMs);
        return visible;
    }

    public async Task<Project?> FindProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var project = await FindProjectAsync(connection, null, projectId, cancellationToken);
        return project is not null && TenantContext.CompanyId is Guid companyId && project.OrganizationId != companyId ? null : project;
    }

    public Task<IReadOnlyList<Project>> FindProjectsAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken, bool includeStatistics = false) =>
        projectIds.Count == 0 ? Task.FromResult<IReadOnlyList<Project>>([])
            : ReadProjectsAsync(null, cancellationToken, includeStatistics, projectIds: projectIds);

    public async Task<Project?> FindProjectForUserAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        if (!await HasUserPermissionAsync(actor, role, PermissionCodes.ProjectView, ct)) return null;
        if (AuthorizationPolicy.TryGetRequestProjectGrant(projectId, actor, out var grant) && grant?.Allows(PermissionCodes.ProjectView) != true) return null;
        var project = (await ReadProjectsAsync(projectId, ct)).SingleOrDefault();
        if (project is null) return null;
        if (grant is not null)
            return AuthorizationPolicy.ApplyCapabilities(grant with { Resource = grant.Resource with { Project = project } });
        return (await ApplyCapabilitiesAsync([project], actor, ct)).SingleOrDefault();
    }

    public async Task<bool> HasProjectReadAccessAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        return await AuthorizationPolicy.CanAsync(this, projectId, actor, PermissionCodes.ProjectView, cancellationToken);
    }

    public async Task<bool> HasProjectContentReadAccessAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        return await AuthorizationPolicy.CanAsync(this, projectId, actor, PermissionCodes.ProjectContentView, cancellationToken);
    }

    public async Task<bool> HasChildProjectsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM project WHERE parent_project_id=@ProjectId)",
            new { ProjectId = projectId },
            cancellationToken: cancellationToken)) == 1;
    }

    public async Task DeleteProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var deletedProject = await connection.QuerySingleOrDefaultAsync<DeletedProjectNumberRow>(new CommandDefinition(
                """
                SELECT project.id,project.code,project.organization_id,project.parent_project_id,project.project_type_code,
                       project.customer_code,project.customer_project_sequence,organization.project_company_code
                FROM project LEFT JOIN project_organization organization ON organization.id=project.organization_id
                WHERE project.id=@ProjectId FOR UPDATE
                """,
                new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
            if (deletedProject is null) throw new PdmNotFoundException("项目不存在。");

            var dependencies = await connection.QuerySingleAsync<ProjectDependencyRow>(new CommandDefinition(
                """
                SELECT
                    (SELECT COUNT(*) FROM project WHERE parent_project_id=@ProjectId) ChildCount,
                    (SELECT COUNT(*) FROM document WHERE project_id=@ProjectId) DocumentCount,
                    (SELECT COUNT(*) FROM bom_item WHERE project_id=@ProjectId) BomCount,
                    (SELECT COUNT(*) FROM reference_snapshot WHERE project_id=@ProjectId) SnapshotCount,
                    (SELECT COUNT(*) FROM release_package WHERE project_id=@ProjectId) ReleasePackageCount
                """,
                new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
            if (dependencies.ChildCount > 0) throw new PdmConflictException("该项目存在子项目，请先删除子项目。");
            if (dependencies.DocumentCount > 0) throw new PdmConflictException("该项目存在受控图档，不能删除。");
            if (dependencies.BomCount > 0) throw new PdmConflictException("该项目存在BOM数据，不能删除。");
            if (dependencies.SnapshotCount > 0) throw new PdmConflictException("该项目存在设计树快照，不能删除。");
            if (dependencies.ReleasePackageCount > 0) throw new PdmConflictException("该项目存在审批或发布包，不能删除。");

            var serialNumbers = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT serial_number FROM project_serial_number WHERE project_id=@ProjectId ORDER BY sequence_no FOR UPDATE",
                new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken))).ToArray();
            if (deletedProject.OrganizationId is not null && !string.IsNullOrWhiteSpace(deletedProject.ProjectCompanyCode))
            {
                if (deletedProject.ParentProjectId is null
                    && TryParseProjectSequence(deletedProject.Code, deletedProject.ProjectTypeCode, deletedProject.ProjectCompanyCode, out var projectSequence))
                {
                    await connection.ExecuteAsync(new CommandDefinition(
                        "INSERT IGNORE INTO released_project_type_number(organization_id,project_type_code,sequence_value,released_at) VALUES(@OrganizationId,@ProjectTypeCode,@Sequence,@Now)",
                        new { OrganizationId = deletedProject.OrganizationId.Value, deletedProject.ProjectTypeCode, Sequence = projectSequence, Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));
                    if (!string.IsNullOrWhiteSpace(deletedProject.CustomerCode) && deletedProject.CustomerProjectSequence is not null)
                        await connection.ExecuteAsync(new CommandDefinition(
                            "INSERT IGNORE INTO released_customer_project_number(organization_id,customer_code,sequence_value,released_at) VALUES(@OrganizationId,@CustomerCode,@Sequence,@Now)",
                            new { OrganizationId = deletedProject.OrganizationId.Value, CustomerCode = deletedProject.CustomerCode, Sequence = deletedProject.CustomerProjectSequence.Value, Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));
                }

                var serialSequences = serialNumbers
                    .Select(serial => TryParseSerialSequence(serial, deletedProject.ProjectCompanyCode, out var value) ? value : (int?)null)
                    .Where(value => value is not null)
                    .Select(value => value!.Value)
                    .Distinct()
                    .ToArray();
                if (serialSequences.Length > 0)
                    await connection.ExecuteAsync(new CommandDefinition(
                        "INSERT IGNORE INTO released_serial_number(organization_id,sequence_value,released_at) VALUES(@OrganizationId,@Sequence,@Now)",
                        serialSequences.Select(value => new { OrganizationId = deletedProject.OrganizationId.Value, Sequence = value, Now = timeProvider.GetUtcNow().UtcDateTime }), transaction, cancellationToken: cancellationToken));
            }

            await connection.ExecuteAsync(new CommandDefinition(
                """
                DELETE FROM project_user_access WHERE project_id=@ProjectId;
                DELETE FROM project_assignment WHERE project_id=@ProjectId;
                DELETE FROM project_responsible WHERE project_id=@ProjectId;
                DELETE FROM project_serial_number WHERE project_id=@ProjectId;
                DELETE FROM project WHERE id=@ProjectId;
                """,
                new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number == 1451)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("该项目仍有关联业务数据，不能删除。");
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<Project> CreateProjectAsync(CreateProjectCommand command, string actor, CancellationToken cancellationToken)
    {
        var project = new Project(
            Guid.NewGuid(),
            command.Code,
            command.Name,
            command.Owner,
            command.VaultLocation,
            command.ReleaseLocation,
            true) { OrganizationId = TenantContext.CompanyId };
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO project(id,code,name,owner,vault_location,release_location,organization_id,is_active,row_version,created_at,updated_at)
                VALUES(@Id,@Code,@Name,@Owner,@VaultLocation,@ReleaseLocation,@OrganizationId,1,1,@Now,@Now)
                """,
                new { project.Id, project.Code, project.Name, project.Owner, project.VaultLocation, project.ReleaseLocation, project.OrganizationId, Now = now },
                transaction,
                cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO project_responsible(project_id,username,assigned_at) VALUES(@ProjectId,@Username,@Now)",
                new { ProjectId = project.Id, Username = actor, Now = now }, transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
            return project with { ResponsibleUsers = [actor], CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)) };
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("项目编码已经存在。");
        }
    }

    public async Task<IReadOnlyList<ProjectOrganization>> ListActiveProjectOrganizationsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<ProjectOrganizationRow>(new CommandDefinition("""
            SELECT id,name,project_company_code ProjectCompanyCode,model_company_code ModelCompanyCode,
                   crm_company_name CrmCompanyName,is_active IsActive
            FROM project_organization WHERE is_active=1 ORDER BY project_company_code
            """, cancellationToken: cancellationToken));
        return rows.Select(row => new ProjectOrganization(row.Id, row.Name, row.ProjectCompanyCode, row.ModelCompanyCode, row.CrmCompanyName, row.IsActive)).ToArray();
    }

    public async Task<ProjectNumberingOptions> GetProjectNumberingOptionsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var organizationRows = await connection.QueryAsync<ProjectOrganizationRow>(new CommandDefinition(
            """
            SELECT organization.id,organization.name,organization.project_company_code ProjectCompanyCode,
                   organization.model_company_code ModelCompanyCode,organization.crm_company_name CrmCompanyName,
                   organization.is_active IsActive,COALESCE(project_counter.current_value,0) CurrentProjectSequence,
                   COALESCE(serial_counter.current_value,0) CurrentSerialSequence
            FROM project_organization organization
            LEFT JOIN project_number_counter project_counter ON project_counter.organization_id=organization.id
            LEFT JOIN serial_number_counter serial_counter ON serial_counter.organization_id=organization.id
            WHERE organization.is_active=1 ORDER BY organization.project_company_code
            """,
            cancellationToken: cancellationToken));
        var organizations = organizationRows.Select(row => new ProjectOrganization(
            row.Id,
            row.Name,
            row.ProjectCompanyCode,
            row.ModelCompanyCode,
            row.CrmCompanyName,
            row.IsActive,
            checked((int)row.CurrentProjectSequence),
            checked((int)row.CurrentSerialSequence))).ToArray();
        var projectTypeRows = await connection.QueryAsync<ProjectTypeDefinitionRow>(new CommandDefinition(
            "SELECT code,name,is_active IsActive FROM project_type_definition WHERE is_active=1 ORDER BY code",
            cancellationToken: cancellationToken));
        var equipmentTypeRows = await connection.QueryAsync<EquipmentTypeDefinitionRow>(new CommandDefinition(
            "SELECT code,name,is_active IsActive FROM equipment_type_definition WHERE is_active=1 ORDER BY code",
            cancellationToken: cancellationToken));
        var projectTypes = projectTypeRows.Select(row => new ProjectTypeDefinition(row.Code, row.Name, row.IsActive)).ToArray();
        var equipmentTypes = equipmentTypeRows.Select(row => new EquipmentTypeDefinition(row.Code, row.Name, row.IsActive)).ToArray();
        return new ProjectNumberingOptions(organizations.ToArray(), projectTypes.ToArray(), equipmentTypes.ToArray());
    }

    public async Task<ProjectNumberingOptions> AdvanceOrganizationCountersAsync(Guid organizationId, int currentProjectSequence, int currentSerialSequence, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM project_organization WHERE id=@OrganizationId FOR UPDATE",
            new { OrganizationId = organizationId }, transaction, cancellationToken: cancellationToken));
        if (exists == 0) throw new PdmNotFoundException("组织不存在。");
        await connection.ExecuteAsync(new CommandDefinition("INSERT IGNORE INTO project_number_counter(organization_id,current_value) VALUES(@OrganizationId,0)", new { OrganizationId = organizationId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition("INSERT IGNORE INTO serial_number_counter(organization_id,current_value) VALUES(@OrganizationId,0)", new { OrganizationId = organizationId }, transaction, cancellationToken: cancellationToken));
        var currentProject = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT current_value FROM project_number_counter WHERE organization_id=@OrganizationId FOR UPDATE", new { OrganizationId = organizationId }, transaction, cancellationToken: cancellationToken));
        var currentSerial = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT current_value FROM serial_number_counter WHERE organization_id=@OrganizationId FOR UPDATE", new { OrganizationId = organizationId }, transaction, cancellationToken: cancellationToken));
        if (currentProjectSequence < currentProject || currentSerialSequence < currentSerial)
            throw new PdmRuleException("流水基线只能向前调整，不能小于系统当前值。");
        await connection.ExecuteAsync(new CommandDefinition("UPDATE project_number_counter SET current_value=@Value WHERE organization_id=@OrganizationId", new { OrganizationId = organizationId, Value = currentProjectSequence }, transaction, cancellationToken: cancellationToken));
        // 旧版组织基线操作明确将所有现有类型统一向前推进，日常取号仍独立。
        await connection.ExecuteAsync(new CommandDefinition("INSERT INTO project_type_number_counter(organization_id,project_type_code,current_value) SELECT @OrganizationId,code,@Value FROM project_type_definition ON DUPLICATE KEY UPDATE current_value=GREATEST(current_value,@Value)", new { OrganizationId = organizationId, Value = currentProjectSequence }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition("UPDATE serial_number_counter SET current_value=@Value WHERE organization_id=@OrganizationId", new { OrganizationId = organizationId, Value = currentSerialSequence }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await GetProjectNumberingOptionsAsync(cancellationToken);
    }

    public async Task<Project> CreateNumberedProjectAsync(CreateNumberedProjectCommand command, CancellationToken cancellationToken,
        Action<Project>? authorizeChildren = null)
    {
        var now = timeProvider.GetUtcNow();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var application = await LockApplicationApproval(connection, transaction, command, cancellationToken);
            if (application?.HasApprovedProject() == true)
            {
                var existing = await FindProjectAsync(connection, transaction, application.ProjectId!.Value, cancellationToken)
                    ?? throw new PdmConflictException("申请已批准，关联项目已不存在；不能重复建项，请联系管理员。");
                await transaction.CommitAsync(cancellationToken);
                return existing;
            }
            var organization = await connection.QuerySingleOrDefaultAsync<ProjectOrganizationRow>(new CommandDefinition(
                "SELECT id,name,project_company_code,model_company_code,crm_company_name,is_active FROM project_organization WHERE id=@OrganizationId FOR UPDATE",
                new { command.OrganizationId }, transaction, cancellationToken: cancellationToken))
                ?? throw new PdmRuleException("所选组织不存在。");
            if (!organization.IsActive) throw new PdmRuleException("所选组织已停用。");
            var customer = await connection.QuerySingleOrDefaultAsync<CustomerRow>(new CommandDefinition(
                "SELECT id,code,name,is_active IsActive,source_system SourceSystem,last_synced_at LastSyncedAt FROM pdm_customer WHERE id=@CustomerId FOR UPDATE",
                new { command.CustomerId }, transaction, cancellationToken: cancellationToken))
                ?? throw new PdmRuleException("所选客户不存在。");
            if (!customer.IsActive) throw new PdmRuleException("所选客户已停用。");
            if (!string.Equals(customer.SourceSystem, "u9c", StringComparison.OrdinalIgnoreCase))
                throw new PdmRuleException("所选客户不是从U9C同步的数据，请重新选择客户。");

            var projectSequence = await ReserveProjectNumberAsync(connection, transaction, command.OrganizationId, command.ProjectTypeCode, cancellationToken);
            var customerSequence = await ReserveCustomerProjectNumberAsync(connection, transaction, command.OrganizationId, customer.Code, cancellationToken);
            var serialSequences = await ReserveSerialNumbersAsync(connection, transaction, command.OrganizationId, command.Quantity, cancellationToken);
            var code = ProjectNumberAllocation.FormatMainCode(command.ProjectTypeCode, organization.ProjectCompanyCode, projectSequence);
            var deviceModel = $"{organization.ModelCompanyCode}-{command.EquipmentTypeCode}-{customer.Code}-{customerSequence:D3}-00";
            var projectId = Guid.NewGuid();
            var approvedInput = command.ApplicationApproval?.Event.ApprovedData?.Input ?? application?.Data.Input;
            var project = BuildNumberedProject(
                projectId, code, command.Name, command.ProjectAlias, command.OrganizationId, organization.Name,
                command.ProjectTypeCode, command.EquipmentTypeCode, customer.Code, customer.Name,
                customerSequence, deviceModel, command.SignedDate, command.Quantity, null, null, command.Owner,
                StorageLocationPolicy.ProjectStorageLocation(command.VaultLocation, code, $"{code}-0"),
                StorageLocationPolicy.ProjectStorageLocation(command.ReleaseLocation, code, $"{code}-0"), organization.ProjectCompanyCode, serialSequences)
                with { RootProjectId = projectId, BomItemCategoryCode = command.BomItemCategoryCode, ResponsibleUsers = [command.Owner],
                    SourceApplicationId = application?.Id, SourceApplicationNumber = application?.Number,
                    IsSpecialInitiation = approvedInput?.IsSpecial ?? false, DeliveryDate = approvedInput?.DeliveryDate };
            if (command.Children.Count > 0)
            {
                if (authorizeChildren is null || command.ApplicationApproval is not null)
                    throw new UnauthorizedAccessException("当前建项操作没有创建子项目的权限。");
                authorizeChildren(project);
            }
            await InsertNumberedProjectAsync(connection, transaction, project, now.UtcDateTime, cancellationToken);
            if (command.Children.Count > 0)
            {
                var childSequences = ProjectChildCreation.AllocateSequences([], command.Children.Count);
                var childCommand = new CreateSubprojectsCommand(project.Id, command.Children, command.VaultLocation, command.ReleaseLocation);
                await InsertSubprojectsAsync(connection, transaction, project, code, organization, childCommand, childSequences, command.Owner, now, cancellationToken);
                await EnsureProjectFolderTreeAsync(connection, transaction, project.Id, cancellationToken);
                await InsertAuditAsync(connection, transaction, AuditParameters(ProjectChildCreation.CreateAudit(project, command.Owner, now)), cancellationToken);
            }
            if (application is not null) await CompleteApplicationApproval(connection, transaction, application, command.ApplicationApproval!, project, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return project;
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("项目号、客户项目流水号或序列号发生冲突，请重试。");
        }
    }

    public async Task<Project> CreateSubprojectAsync(CreateSubprojectCommand command, CancellationToken cancellationToken)
        => (await CreateSubprojectsAsync(command.ToBatch(), null, cancellationToken)).Single();

    public async Task<string> PreviewNextProjectCodeAsync(Guid organizationId, string projectTypeCode, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var preview = await connection.QuerySingleOrDefaultAsync<ProjectNumberCandidateRow>(new CommandDefinition($"""
            SELECT organization.project_company_code CompanyCode,
                   GREATEST(COALESCE(counter.current_value,0), (SELECT {UsedProjectNumberFloorSql})) CurrentSequence,
                   ({AvailableReleasedProjectNumberSql}) ReleasedSequence
            FROM project_organization organization
            LEFT JOIN project_type_number_counter counter ON counter.organization_id=organization.id AND counter.project_type_code=@ProjectTypeCode
            WHERE organization.id=@OrganizationId AND organization.is_active=1
            """, new { OrganizationId = organizationId, ProjectTypeCode = projectTypeCode }, cancellationToken: cancellationToken))
            ?? throw new PdmRuleException("所选组织不存在或已停用。");
        var sequence = ProjectNumberAllocation.SelectMainSequence(projectTypeCode, preview.CurrentSequence, preview.ReleasedSequence);
        return ProjectNumberAllocation.FormatMainCode(projectTypeCode, preview.CompanyCode, sequence);
    }

    private sealed class ProjectNumberCandidateRow
    {
        public string CompanyCode { get; init; } = "";
        public int CurrentSequence { get; init; }
        public int? ReleasedSequence { get; init; }
    }

    private const string UsedSubprojectSequencesSql =
        "SELECT child_sequence FROM project WHERE parent_project_id=@ParentProjectId AND child_sequence IS NOT NULL ORDER BY child_sequence";

    public async Task<IReadOnlyList<int>> ListUsedChildProjectSequencesAsync(Guid parentProjectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return (await connection.QueryAsync<int>(new CommandDefinition(UsedSubprojectSequencesSql,
            new { ParentProjectId = parentProjectId }, cancellationToken: cancellationToken))).ToArray();
    }

    public async Task<IReadOnlyList<Project>> CreateSubprojectsAsync(CreateSubprojectsCommand command, string? actor, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            var rootId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT COALESCE(root_project_id,id) FROM project WHERE id=@ParentProjectId",
                new { command.ParentProjectId }, transaction, cancellationToken: cancellationToken))
                ?? throw new PdmNotFoundException("主项目不存在。");
            // Match folder initialization's root-first locking order for nested projects.
            var rootCode = await connection.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT code FROM project WHERE id=@RootId FOR UPDATE",
                new { RootId = rootId }, transaction, cancellationToken: cancellationToken));
            if (string.IsNullOrWhiteSpace(rootCode)) throw new PdmRuleException("主项目号不存在。");

            var parent = await connection.QuerySingleOrDefaultAsync<ProjectRow>(new CommandDefinition(
                """
                SELECT p.id,p.code,p.name,p.project_alias,p.organization_id,o.name organization_name,p.project_type_code,
                       p.equipment_type_code,p.customer_code,p.customer_name,p.customer_project_sequence,p.device_model,
                       p.signed_date,p.is_special_initiation,p.source_application_id,p.source_application_number,p.delivery_date,p.historical_updated_date,p.historical_remarks,p.quantity,p.parent_project_id,p.root_project_id,p.child_sequence,p.bom_item_category_code,
                       p.owner,p.vault_location,p.release_location,p.is_active,p.created_at
                FROM project p LEFT JOIN project_organization o ON o.id=p.organization_id
                WHERE p.id=@ParentProjectId FOR UPDATE
                """,
                new { command.ParentProjectId }, transaction, cancellationToken: cancellationToken))
                ?? throw new PdmNotFoundException("主项目不存在。");
            var parentProject = MapProject(parent);
            ProjectChildCreation.RequireParentNumberingData(parentProject);

            var usedChildSequences = (await connection.QueryAsync<int>(new CommandDefinition(
                UsedSubprojectSequencesSql + " FOR UPDATE",
                new { command.ParentProjectId }, transaction, cancellationToken: cancellationToken))).ToArray();
            var childSequences = ProjectChildCreation.AllocateSequences(usedChildSequences, command.Items.Count);
            var organization = await connection.QuerySingleAsync<ProjectOrganizationRow>(new CommandDefinition(
                "SELECT id,name,project_company_code,model_company_code,crm_company_name,is_active FROM project_organization WHERE id=@OrganizationId",
                new { OrganizationId = parent.OrganizationId!.Value }, transaction, cancellationToken: cancellationToken));
            var responsibleUsers = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT username FROM project_responsible WHERE project_id=@ProjectId ORDER BY username",
                new { ProjectId = parent.Id }, transaction, cancellationToken: cancellationToken))).ToArray();
            if (responsibleUsers.Length == 0) responsibleUsers = [parent.Owner];

            var projects = await InsertSubprojectsAsync(connection, transaction,
                parentProject with { ResponsibleUsers = responsibleUsers, RootProjectId = rootId },
                rootCode, organization, command, childSequences, actor, now, cancellationToken);
            await EnsureProjectFolderTreeAsync(connection, transaction, rootId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return projects;
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("子项目号或序列号发生冲突，请重试。");
        }
    }

    private async Task<IReadOnlyList<Project>> InsertSubprojectsAsync(MySqlConnection connection, DbTransaction transaction,
        Project parent, string rootCode, ProjectOrganizationRow organization, CreateSubprojectsCommand command, IReadOnlyList<int> childSequences,
        string? actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var vaultRoot = command.VaultRoot ?? StorageLocationPolicy.ProjectStorageRoot(parent.VaultLocation, rootCode);
        var releaseRoot = command.ReleaseRoot ?? StorageLocationPolicy.ProjectStorageRoot(parent.ReleaseLocation, rootCode);
        var projects = new List<Project>(command.Items.Count);
        foreach (var (item, childSequence) in command.Items.Zip(childSequences))
        {
            var serialSequences = await ReserveSerialNumbersAsync(connection, transaction, organization.Id, item.Quantity, cancellationToken);
            var serialNumbers = serialSequences.Select(value => $"{organization.ProjectCompanyCode}{value:D7}").ToArray();
            var project = ProjectChildCreation.Build(parent, rootCode, vaultRoot, releaseRoot, organization.ModelCompanyCode, item, childSequence, serialNumbers);
            await InsertNumberedProjectAsync(connection, transaction, project, now.UtcDateTime, cancellationToken);
            if (actor is not null)
                await InsertAuditAsync(connection, transaction, AuditParameters(ProjectChildCreation.CreateAudit(project, actor, now)), cancellationToken);
            projects.Add(project);
        }
        return projects;
    }

    public async Task<IReadOnlyList<PdmDocument>> ListDocumentsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<DocumentRow>(new CommandDefinition(
            """
            SELECT d.id,d.project_id,d.folder_id,d.drawing_number,d.name,d.file_name,d.kind,d.lifecycle_state,d.revision_label,
                   d.checked_out_by,d.checked_out_at,d.checkout_session_id,d.checkout_machine,d.checkout_last_heartbeat_at,
                   d.checkout_lease_expires_at,d.checkout_release_requested_by,d.checkout_release_requested_at,
                   d.checkout_release_request_reason,d.row_version,d.updated_at,d.deleted_at,d.deleted_by,d.delete_reason,d.purged_at,
                   (SELECT v.property_snapshot_json FROM document_version v WHERE v.document_id=d.id ORDER BY v.created_at DESC LIMIT 1) latest_property_snapshot_json,
                   (SELECT COUNT(*) FROM document_version v WHERE v.document_id=d.id) stored_version_count,
                   (SELECT MAX(v.drawing_version_number) FROM document_version v WHERE v.document_id=d.id) drawing_version_number,
                   (SELECT v.revision_label FROM document_version v JOIN release_package p ON p.id=v.release_package_id
                    WHERE v.document_id=d.id AND v.version_status='Released' AND p.state='Published'
                    ORDER BY v.revision_label DESC LIMIT 1) published_version
            FROM document d
            WHERE d.project_id = @ProjectId AND d.deleted_at IS NULL AND d.purged_at IS NULL
            ORDER BY d.drawing_number, d.kind
            """,
            new { ProjectId = projectId },
            cancellationToken: cancellationToken));
        var nameProperty = await GetBomNamePropertyAsync(connection, cancellationToken);
        return rows.Select(row => MapDocument(row, ResolveDocumentDisplayName(row, nameProperty))).ToArray();
    }

    public Task<IReadOnlyList<PdmDocument>> ListProjectTreeDocumentsAsync(Guid projectId, CancellationToken cancellationToken) =>
        ReadProjectTreeDocumentsAsync(projectId, null, null, null, cancellationToken);

    public async Task<(IReadOnlyList<PdmDocument> Current, IReadOnlyList<PdmDocument> Indexed)> ReadWorkspaceDocumentCandidatesAsync(
        Guid projectId, IReadOnlySet<Guid> visibleFolders, IReadOnlyCollection<Guid> referenceIds, IReadOnlyCollection<string> fileNames, CancellationToken ct)
    {
        if (visibleFolders.Count == 0 && referenceIds.Count == 0 && fileNames.Count == 0) return ([], []);
        var indexed = await ReadProjectTreeDocumentsAsync(projectId, null, referenceIds, fileNames, ct, visibleFolders);
        // 项目族查询在每个项目内按图号、类型排序，与当前项目原有顺序一致。
        return (indexed.Where(item => item.ProjectId == projectId && item.FolderId is Guid folder && visibleFolders.Contains(folder)).ToArray(), indexed);
    }

    public Task<IReadOnlyList<PdmDocument>> ListWorkspaceDocumentsAsync(Guid projectId, IReadOnlyCollection<Guid> documentIds,
        IReadOnlyCollection<string> fileNames, CancellationToken ct) => documentIds.Count == 0 && fileNames.Count == 0
            ? Task.FromResult<IReadOnlyList<PdmDocument>>([])
            : ReadProjectTreeDocumentsAsync(projectId, null, documentIds, fileNames, ct);

    public Task<IReadOnlyList<PdmDocument>> ListFolderDocumentsAsync(Guid projectId, Guid folderId, CancellationToken ct) =>
        ReadProjectTreeDocumentsAsync(projectId, folderId, null, null, ct);

    private async Task<IReadOnlyList<PdmDocument>> ReadProjectTreeDocumentsAsync(Guid projectId, Guid? folderId,
        IReadOnlyCollection<Guid>? documentIds, IReadOnlyCollection<string>? fileNames, CancellationToken cancellationToken,
        IReadOnlySet<Guid>? visibleCurrentFolders = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var currentProject = visibleCurrentFolders is { Count: > 0 } ? "OR (d.project_id=@ProjectId AND d.folder_id IN @CurrentFolders)" : "";
        var rows = await connection.QueryAsync<DocumentRow>(new CommandDefinition(
            $"""
            SELECT d.id,d.project_id,d.folder_id,d.drawing_number,d.name,d.file_name,d.kind,d.lifecycle_state,d.revision_label,
                   d.checked_out_by,d.checked_out_at,d.checkout_session_id,d.checkout_machine,d.checkout_last_heartbeat_at,
                   d.checkout_lease_expires_at,d.checkout_release_requested_by,d.checkout_release_requested_at,
                   d.checkout_release_request_reason,d.row_version,d.updated_at,d.deleted_at,d.deleted_by,d.delete_reason,d.purged_at,
                   (SELECT v.property_snapshot_json FROM document_version v WHERE v.document_id=d.id ORDER BY v.created_at DESC LIMIT 1) latest_property_snapshot_json,
                   (SELECT COUNT(*) FROM document_version v WHERE v.document_id=d.id) stored_version_count,
                   (SELECT MAX(v.drawing_version_number) FROM document_version v WHERE v.document_id=d.id) drawing_version_number,
                   (SELECT v.revision_label FROM document_version v JOIN release_package p ON p.id=v.release_package_id
                    WHERE v.document_id=d.id AND v.version_status='Released' AND p.state='Published'
                    ORDER BY v.revision_label DESC LIMIT 1) published_version
            FROM document d
            INNER JOIN project requested ON requested.id=@ProjectId
            INNER JOIN project owner_project ON owner_project.id=d.project_id
            WHERE (owner_project.id=COALESCE(requested.parent_project_id,requested.id)
               OR owner_project.parent_project_id=COALESCE(requested.parent_project_id,requested.id))
              AND d.deleted_at IS NULL AND d.purged_at IS NULL
              AND (@FolderId IS NULL OR d.folder_id=@FolderId)
              AND (@AllDocuments=1 OR d.id IN @DocumentIds OR TRIM(SUBSTRING_INDEX(REPLACE(d.file_name,CHAR(92),'/'),'/',-1)) IN @FileNames {currentProject})
            ORDER BY owner_project.parent_project_id,owner_project.child_sequence,d.drawing_number,d.kind
            """,
            new { ProjectId = projectId, FolderId = folderId, AllDocuments = documentIds is null && fileNames is null, CurrentFolders = visibleCurrentFolders,
                DocumentIds = documentIds?.Count > 0 ? documentIds : new[] { Guid.Empty }, FileNames = fileNames?.Count > 0 ? fileNames : new[] { "" } }, cancellationToken: cancellationToken));
        var nameProperty = await GetBomNamePropertyAsync(connection, cancellationToken);
        return rows.Select(row => MapDocument(row, ResolveDocumentDisplayName(row, nameProperty))).ToArray();
    }

    public async Task<IReadOnlyList<DocumentContentFingerprint>> ListDocumentContentFingerprintsAsync(
        IReadOnlyCollection<Guid> projectIds,
        CancellationToken cancellationToken)
    {
        var ids = (projectIds ?? Array.Empty<Guid>()).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) return Array.Empty<DocumentContentFingerprint>();

        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<DocumentFingerprintRow>(new CommandDefinition(
            """
            SELECT id,project_id,folder_id,drawing_number,name,file_name,kind,lifecycle_state,revision_label,
                   checked_out_by,checked_out_at,checkout_session_id,checkout_machine,checkout_last_heartbeat_at,
                   checkout_lease_expires_at,checkout_release_requested_by,checkout_release_requested_at,
                   checkout_release_request_reason,row_version,updated_at,deleted_at,deleted_by,delete_reason,purged_at,source_fingerprint_sha256
            FROM document
            WHERE project_id IN @ProjectIds AND deleted_at IS NULL AND purged_at IS NULL
            """,
            new { ProjectIds = ids },
            cancellationToken: cancellationToken));
        return rows.Select(row => new DocumentContentFingerprint(MapDocument(row), row.SourceFingerprintSha256 ?? string.Empty)).ToArray();
    }

    public Task<IReadOnlyList<DocumentModelDrawingRelation>> ListDocumentRelationsAsync(Guid projectId, CancellationToken cancellationToken) =>
        ReadDocumentRelationsAsync(projectId, null, cancellationToken);

    public Task<IReadOnlyList<DocumentModelDrawingRelation>> ListWorkspaceDocumentRelationsAsync(Guid projectId,
        IReadOnlyCollection<Guid> documentIds, CancellationToken ct) => documentIds.Count == 0
            ? Task.FromResult<IReadOnlyList<DocumentModelDrawingRelation>>([])
            : ReadDocumentRelationsAsync(projectId, documentIds, ct);

    private async Task<IReadOnlyList<DocumentModelDrawingRelation>> ReadDocumentRelationsAsync(Guid projectId,
        IReadOnlyCollection<Guid>? documentIds, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<DocumentModelDrawingRelation>(new CommandDefinition(
            """
            SELECT relation.model_document_id ModelDocumentId, relation.drawing_document_id DrawingDocumentId
            FROM document_model_drawing_relation relation
            INNER JOIN project requested ON requested.id=@ProjectId
            INNER JOIN project owner_project ON owner_project.id=relation.project_id
            WHERE (owner_project.id=COALESCE(requested.parent_project_id,requested.id)
               OR owner_project.parent_project_id=COALESCE(requested.parent_project_id,requested.id))
              AND (@AllDocuments=1 OR relation.model_document_id IN @DocumentIds OR relation.drawing_document_id IN @DocumentIds)
            ORDER BY relation.model_document_id,relation.drawing_document_id
            """,
            new { ProjectId = projectId, AllDocuments = documentIds is null, DocumentIds = documentIds?.Count > 0 ? documentIds : new[] { Guid.Empty } },
            cancellationToken: cancellationToken));
        // Choose current versions using small metadata before reading large reference payloads.
        var versions = await connection.QueryAsync<PendingDrawingRelationVersionRow>(new CommandDefinition(
            """
            SELECT v.id Id,d.id DocumentId,(v.revision_label=d.revision_label) MatchesRevision,v.created_at CreatedAt
            FROM document d
            INNER JOIN project requested ON requested.id=@ProjectId
            INNER JOIN project owner_project ON owner_project.id=d.project_id
            INNER JOIN document_version v ON v.document_id=d.id
            WHERE (owner_project.id=COALESCE(requested.parent_project_id,requested.id)
               OR owner_project.parent_project_id=COALESCE(requested.parent_project_id,requested.id))
              AND d.kind='Drawing' AND d.deleted_at IS NULL AND d.purged_at IS NULL
            """, new { ProjectId = projectId }, cancellationToken: cancellationToken));
        var versionIds = versions.GroupBy(version => version.DocumentId)
            .Select(group => group.OrderByDescending(version => version.MatchesRevision).ThenByDescending(version => version.CreatedAt).First().Id).ToArray();
        if (versionIds.Length == 0) return rows.ToArray();
        var currentEvidence = await ReadDrawingRelationEvidenceAsync(connection, versionIds, cancellationToken);
        var scope = documentIds?.ToHashSet();
        var relatedDrawingIds = rows.Select(row => row.DrawingDocumentId).ToHashSet();
        var sources = currentEvidence
            .Where(source => scope is null || scope.Contains(source.DocumentId) || relatedDrawingIds.Contains(source.DocumentId)
                || source.Root.Children.Any(node => node.DocumentId.HasValue && scope.Contains(node.DocumentId.Value))).ToArray();
        if (sources.Length == 0) return rows.ToArray();
        var modelIds = sources.Where(source => source.Root.StructureIndexPending)
            .SelectMany(source => DrawingModelRelations.KnownModels(source.Root)).Where(node => node.DocumentId.HasValue)
            .Select(node => node.DocumentId!.Value).Distinct().ToArray();
        if (modelIds.Length == 0) return PendingDrawingRelations.Reconcile(rows, sources, []);
        var modelVersions = await connection.QueryAsync<DrawingRelationModelVersion>(new CommandDefinition(
            """
            SELECT d.id DocumentId,d.project_id ProjectId,d.file_name FileName,d.kind Kind,v.revision_label RevisionLabel
            FROM document d INNER JOIN document_version v ON v.document_id=d.id
            WHERE d.id IN @ModelIds AND d.kind IN ('Part','Assembly') AND d.deleted_at IS NULL AND d.purged_at IS NULL
            """, new { ModelIds = modelIds }, cancellationToken: cancellationToken));
        return PendingDrawingRelations.Reconcile(rows, sources, modelVersions);
    }

    private sealed class PendingDrawingRelationVersionRow
    {
        public Guid Id { get; init; }
        public Guid DocumentId { get; init; }
        public bool MatchesRevision { get; init; }
        public DateTime CreatedAt { get; init; }
    }

    public async Task<IReadOnlyList<DocumentWhereUsed>> ListWhereUsedAsync(Guid documentId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM document WHERE id=@DocumentId)",
            new { DocumentId = documentId }, cancellationToken: cancellationToken)))
            throw new PdmNotFoundException("图档不存在。");

        var snapshotRows = await connection.QueryAsync<WhereUsedSnapshotRow>(new CommandDefinition(
            """
            SELECT project.id project_id,project.code project_code,project.name project_name,snapshot.root_json
            FROM project_reference_root current_root
            INNER JOIN reference_snapshot snapshot ON snapshot.id=current_root.reference_snapshot_id
            INNER JOIN project ON project.id=current_root.project_id
            """,
            cancellationToken: cancellationToken));
        var documentRows = await connection.QueryAsync<DocumentRow>(new CommandDefinition(
            """
            SELECT id,project_id,folder_id,drawing_number,name,file_name,kind,lifecycle_state,revision_label,
                   checked_out_by,checked_out_at,checkout_session_id,checkout_machine,checkout_last_heartbeat_at,
                   checkout_lease_expires_at,checkout_release_requested_by,checkout_release_requested_at,
                   checkout_release_request_reason,row_version,updated_at,deleted_at,deleted_by,delete_reason,purged_at
            FROM document
            WHERE deleted_at IS NULL AND purged_at IS NULL
            """,
            cancellationToken: cancellationToken));
        var documentsById = documentRows.Select(row => MapDocument(row)).ToDictionary(document => document.Id);
        var result = new List<DocumentWhereUsed>();
        foreach (var row in snapshotRows)
        {
            var root = JsonSerializer.Deserialize<DocumentReferenceNode>(row.RootJson, jsonOptions)
                ?? throw new InvalidDataException("引用树快照损坏。");
            CollectWhereUsed(root, documentId, row, documentsById, result);
        }

        return result
            .OrderBy(item => item.ProjectCode)
            .ThenBy(item => item.ParentDrawingNumber)
            .ThenBy(item => item.InstancePath)
            .ToArray();
    }

    private static void CollectWhereUsed(
        DocumentReferenceNode parent,
        Guid documentId,
        WhereUsedSnapshotRow project,
        IReadOnlyDictionary<Guid, PdmDocument> documentsById,
        ICollection<DocumentWhereUsed> result)
    {
        if (parent.DocumentId is Guid parentDocumentId && documentsById.TryGetValue(parentDocumentId, out var parentDocument))
        {
            foreach (var child in parent.Children.Where(child => child.DocumentId == documentId))
            {
                result.Add(new DocumentWhereUsed(
                    documentId,
                    parentDocumentId,
                    project.ProjectId,
                    project.ProjectCode,
                    project.ProjectName,
                    parentDocument.DrawingNumber,
                    parentDocument.Name,
                    parentDocument.FileName,
                    parentDocument.Kind,
                    parentDocument.State,
                    parentDocument.Revision,
                    child.InstancePath,
                    child.Configuration,
                    child.Quantity));
            }
        }

        foreach (var child in parent.Children) CollectWhereUsed(child, documentId, project, documentsById, result);
    }

    public async Task<PdmDocument?> FindDocumentAsync(Guid documentId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await FindDocumentAsync(connection, null, documentId, cancellationToken)
            ?? (await FindPendingArchiveDocumentAsync(connection, null, documentId, cancellationToken))?.Document;
    }

    public async Task<PdmDocument> RegisterDocumentAsync(RegisterDocumentCommand command, string actor, CancellationToken cancellationToken)
    {
        await EnsureProjectFolderTreeAsync(command.ProjectId, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var projectActive = await connection.ExecuteScalarAsync<bool?>(new CommandDefinition(
            "SELECT is_active FROM project WHERE id=@ProjectId FOR UPDATE",
            new { command.ProjectId },
            transaction,
            cancellationToken: cancellationToken));
        if (projectActive != true)
        {
            throw new PdmNotFoundException("项目不存在或已停用。");
        }

        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM document WHERE project_id=@ProjectId AND file_name=@FileName AND deleted_at IS NOT NULL AND purged_at IS NULL)",
            new { command.ProjectId, command.FileName }, transaction, cancellationToken: cancellationToken)))
            throw new PdmConflictException($"同名图档{command.FileName}仍在30天回收站中，请先恢复或等待恢复期结束。");

        if (!string.IsNullOrWhiteSpace(command.SourceSha256))
        {
            var matches = (await connection.QueryAsync<RegistrationFingerprintRow>(new CommandDefinition(
                """
                SELECT id,file_name,source_fingerprint_sha256
                FROM document
                WHERE project_id=@ProjectId
                  AND file_name=@FileName
                  AND purged_at IS NULL
                FOR UPDATE
                """,
                new { command.ProjectId, command.FileName },
                transaction,
                cancellationToken: cancellationToken))).ToArray();
            var sameName = matches.FirstOrDefault(item => string.Equals(item.FileName, command.FileName, StringComparison.OrdinalIgnoreCase));
            if (sameName is not null
                && !string.Equals(sameName.SourceFingerprintSha256, command.SourceSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new PdmConflictException($"项目中已存在同名但内容不同的图档{command.FileName}，不能覆盖或自动升版。");
            }
        }

        var folderId = await ResolveDocumentFolderAsync(connection, transaction, command.ProjectId, command.FolderId, cancellationToken);
        var documentId = Guid.NewGuid();
        var now = timeProvider.GetUtcNow();
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO document(id,project_id,folder_id,drawing_number,name,file_name,source_fingerprint_sha256,kind,lifecycle_state,revision_label,checked_out_by,checked_out_at,row_version,created_at,updated_at)
            VALUES(@Id,@ProjectId,@FolderId,@DrawingNumber,@Name,@FileName,@SourceSha256,@Kind,'Work','W1',NULL,NULL,1,@Now,@Now)
            ON DUPLICATE KEY UPDATE folder_id=COALESCE(document.folder_id,VALUES(folder_id))
            """,
            new
            {
                Id = documentId,
                command.ProjectId,
                FolderId = folderId,
                command.DrawingNumber,
                command.Name,
                command.FileName,
                command.SourceSha256,
                Kind = command.Kind.ToString(),
                Now = now.UtcDateTime
            },
            transaction,
            cancellationToken: cancellationToken));

        var row = await connection.QuerySingleAsync<DocumentRow>(new CommandDefinition(
            """
            SELECT id,project_id,folder_id,drawing_number,name,file_name,kind,lifecycle_state,revision_label,
                   checked_out_by,checked_out_at,checkout_session_id,checkout_machine,checkout_last_heartbeat_at,
                   checkout_lease_expires_at,checkout_release_requested_by,checkout_release_requested_at,
                   checkout_release_request_reason,row_version,updated_at,deleted_at,deleted_by,delete_reason,purged_at
            FROM document WHERE project_id=@ProjectId AND file_name=@FileName AND purged_at IS NULL
            """,
            new { command.ProjectId, command.FileName },
            transaction,
            cancellationToken: cancellationToken));
        if (command.RelatedModelDocumentId is Guid relatedModelDocumentId)
        {
            var relatedModelExists = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS(SELECT 1 FROM document WHERE id=@ModelDocumentId AND project_id=@ProjectId AND kind IN ('Assembly','Part'))",
                new { ModelDocumentId = relatedModelDocumentId, command.ProjectId },
                transaction,
                cancellationToken: cancellationToken));
            if (!relatedModelExists) throw new PdmRuleException("工程图只能关联同一项目中的装配体或零件。");
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO document_model_drawing_relation(drawing_document_id,model_document_id,project_id,created_at,updated_at)
                SELECT @DrawingDocumentId,model.id,@ProjectId,@Now,@Now
                FROM document model
                WHERE model.id=@ModelDocumentId AND model.project_id=@ProjectId AND model.kind IN ('Assembly','Part')
                ON DUPLICATE KEY UPDATE model_document_id=VALUES(model_document_id),project_id=VALUES(project_id),updated_at=VALUES(updated_at)
                """,
                new { DrawingDocumentId = row.Id, ModelDocumentId = relatedModelDocumentId, command.ProjectId, Now = now.UtcDateTime },
                transaction,
                cancellationToken: cancellationToken));
        }
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO document_user_access(document_id,username,can_read,granted_at)
            VALUES(@DocumentId,@Actor,1,@Now)
            ON DUPLICATE KEY UPDATE can_read=1
            """,
            new { DocumentId = row.Id, Actor = actor, Now = now.UtcDateTime },
            transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return MapDocument(row);
    }

    public Task<bool> HasDocumentReadAccessAsync(Guid documentId, string actor, UserRole role, CancellationToken cancellationToken) =>
        HasDocumentAccessAsync(documentId, actor, role, FolderAccess.View, cancellationToken);

    public async Task<bool> HasDocumentAccessAsync(Guid documentId, string actor, UserRole role, FolderAccess requiredAccess, CancellationToken cancellationToken)
    {
        var document = await FindDocumentAsync(documentId, cancellationToken);
        if (document is null || !await HasProjectContentReadAccessAsync(document.ProjectId, actor, role, cancellationToken)) return false;
        var folders = await ReadProjectFoldersAsync(document.ProjectId, actor, role, cancellationToken, document.FolderId, document.FolderId is null);
        var folder = document.FolderId is null
            ? folders.FirstOrDefault(item => item.TargetProjectId == document.ProjectId && item.TemplateKey == "mechanical.project")
            : folders.FirstOrDefault(item => item.Id == document.FolderId.Value);
        return folder is not null && (folder.EffectiveAccess & requiredAccess) == requiredAccess;
    }

    public async Task<DocumentReferenceNode?> GetReferenceTreeAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await FindCurrentReferenceSnapshotAsync(connection, projectId, cancellationToken);
        return row is null ? null : JsonSerializer.Deserialize<DocumentReferenceNode>(row.RootJson, jsonOptions);
    }

    public async Task<CadReferenceSnapshot?> GetLatestReferenceSnapshotAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await FindCurrentReferenceSnapshotAsync(connection, projectId, cancellationToken);
        if (row is null) return null;
        var root = JsonSerializer.Deserialize<DocumentReferenceNode>(row.RootJson, jsonOptions)
            ?? throw new InvalidDataException("引用树快照损坏。");
        return new CadReferenceSnapshot(row.Id, row.ProjectId, row.RootDocumentId, DateTime.SpecifyKind(row.CapturedAt, DateTimeKind.Utc), row.CapturedBy, root, row.Sha256);
    }

    private async Task<ReferenceSnapshotRow?> FindCurrentReferenceSnapshotAsync(
        System.Data.Common.DbConnection connection,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        return await connection.QuerySingleOrDefaultAsync<ReferenceSnapshotRow>(new CommandDefinition(
            """
            SELECT rs.id, rs.project_id, rs.root_document_id, rs.captured_at, rs.captured_by, rs.sha256, rs.root_json
            FROM project_reference_root current_root
            INNER JOIN reference_snapshot rs ON rs.id = current_root.reference_snapshot_id
            WHERE current_root.project_id = @ProjectId
            """,
            new { ProjectId = projectId },
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<DocumentReferenceNode>> ListNativeReferenceIndexesAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ListNativeReferenceIndexesCoreAsync(connection, null, projectId, cancellationToken);
    }

    private async Task<IReadOnlyList<DocumentReferenceNode>> ListNativeReferenceIndexesCoreAsync(
        System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        Guid projectId, CancellationToken cancellationToken)
    {
        // Rank only metadata in managed memory to keep large JSON out of filesorts.
        // Most rows are covered by the index; long legacy keys retain their full values.
        var indexes = await connection.QueryAsync<NativeReferenceIndexRow>(new CommandDefinition(
            """
            SELECT id, root_document_id, captured_at,
                native_inventory_configuration AS configuration,
                native_inventory_revision AS revision
            FROM reference_snapshot WHERE project_id=@ProjectId AND native_inventory_scan_class=1
            UNION ALL
            SELECT id, root_document_id, captured_at,
                JSON_UNQUOTE(JSON_EXTRACT(root_json,'$.configuration')) AS configuration,
                JSON_UNQUOTE(JSON_EXTRACT(root_json,'$.revision.display')) AS revision
            FROM reference_snapshot WHERE project_id=@ProjectId AND native_inventory_scan_class=2
            """, new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        var ids = indexes.GroupBy(index => (index.RootDocumentId, index.Configuration, index.Revision))
            .Select(group => group.OrderByDescending(index => index.CapturedAt).ThenByDescending(index => index.Id).First().Id).ToArray();
        if (ids.Length == 0) return [];
        var roots = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT root_json FROM reference_snapshot WHERE id IN @Ids",
            new { Ids = ids }, transaction, cancellationToken: cancellationToken));
        return roots.Select(root => JsonSerializer.Deserialize<DocumentReferenceNode>(root, jsonOptions)
            ?? throw new InvalidDataException("原生引用索引损坏。")).ToArray();
    }

    public async Task<CadReferenceSnapshot?> GetProjectReferenceRootAsync(Guid projectId, Guid rootDocumentId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var id = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT reference_snapshot_id FROM project_reference_roots WHERE project_id=@ProjectId AND root_document_id=@RootDocumentId",
            new { ProjectId = projectId, RootDocumentId = rootDocumentId }, cancellationToken: cancellationToken));
        return id.HasValue ? await FindReferenceSnapshotAsync(id.Value, cancellationToken) : null;
    }

    public async Task<CadReferenceSnapshot?> FindReferenceSnapshotAsync(Guid snapshotId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<ReferenceSnapshotRow>(new CommandDefinition(
            "SELECT id,project_id,root_document_id,captured_at,captured_by,sha256,root_json FROM reference_snapshot WHERE id=@SnapshotId",
            new { SnapshotId = snapshotId }, cancellationToken: cancellationToken));
        if (row is null) return null;
        var root = JsonSerializer.Deserialize<DocumentReferenceNode>(row.RootJson, jsonOptions)
            ?? throw new InvalidDataException("引用树快照损坏。");
        return new CadReferenceSnapshot(row.Id, row.ProjectId, row.RootDocumentId, AsUtc(row.CapturedAt), row.CapturedBy, root, row.Sha256);
    }

    public async Task<IReadOnlyList<BomItem>> GetBomAsync(Guid projectId, BomKind kind, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await ReadBomItemsAsync(connection, projectId, kind, cancellationToken);
        if (rows.Length == 0) return rows;
        var confirmations = await connection.QueryAsync<(Guid BomItemId, string ConfirmationJson)>(new CommandDefinition(
            "SELECT bom_item_id AS BomItemId, confirmation_json AS ConfirmationJson FROM bom_release_confirmation WHERE project_id=@ProjectId",
            new { ProjectId = projectId }, cancellationToken: cancellationToken));
        return await BomReleaseReviewReader.AttachAsync(this, projectId, rows,
            confirmations.ToDictionary(row => row.BomItemId, row => JsonSerializer.Deserialize<BomReleaseConfirmation>(row.ConfirmationJson, jsonOptions)!), cancellationToken);
    }

    public async Task<IReadOnlyList<BomItem>> GetBomItemsForUpdateAsync(Guid projectId, BomKind kind, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadBomItemsAsync(connection, projectId, kind, ct);
    }

    private static async Task<BomItem[]> ReadBomItemsAsync(DbConnection connection, Guid projectId, BomKind kind, CancellationToken cancellationToken)
        => (await ReadBomRowsAsync(connection, projectId, [kind.ToString()], cancellationToken)).Select(MapBomItem).ToArray();

    private static readonly string[] MechanicalKinds = ArchiveBomSource.Kinds.Select(kind => kind.ToString()).ToArray();
    private static readonly string[] WorkingKinds = [.. MechanicalKinds, nameof(BomKind.Electrical)];

    public async Task<ArchiveBomSource> ReadArchiveBomSourceAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await ReadBomRowsAsync(connection, projectId, MechanicalKinds, ct);
        return new ArchiveBomSource(rows.Select(MapBomItem).ToArray(), rows.ToDictionary(row => row.Id, row => row.RowVersion));
    }

    private const string SelectBomRows =
        """
            SELECT id, project_id, bom_kind, sequence_no, drawing_number, name, quantity, unit, material, specification, remark, brand, surface_treatment, heat_treatment, weight, is_wear_part, impact_stage, inventory_replacement_material_code, inventory_replacement_original_material_codes, revision_label, is_complete,
                   source_document_id, source_configuration, source_instance_path, parent_drawing_number,
                   engineering_kit_reference_id,engineering_kit_id,engineering_kit_revision_id,engineering_kit_code,engineering_kit_version_no,engineering_kit_component_id,engineering_kit_component_optional,relation_allocations_json,engineering_kit_relation_allocations_json,is_summary_quantity,source_quantity_state_json,master_filled_fields,copied_from_bom_item_id,copied_from_release_package_id,
                   (SELECT s.main_bom_item_id FROM material_relation_selection s WHERE s.project_id=bom_item.project_id AND s.accessory_bom_item_id=bom_item.id) AS relation_main_bom_item_id,
                   item_source, is_manually_overridden, is_pending_removal,
                   is_pending_classification, is_manual_unmatched, is_manually_retained, is_manually_excluded, is_release_excluded, release_exclusion_reason,
                   reconciliation_status, reconciliation_note, reconciliation_updated_by, reconciliation_updated_at,
                   deleted_at, deleted_by, delete_reason,
                   property_writeback_status, row_version
            FROM bom_item
            WHERE project_id = @ProjectId AND bom_kind IN @Kinds
        """;

    private const string OrderBomRows = " ORDER BY bom_kind, sequence_no";

    private static Task<IEnumerable<BomRow>> ReadBomRowsAsync(DbConnection connection, Guid projectId,
        string[] kinds, CancellationToken cancellationToken, DbTransaction? forUpdate = null) =>
        connection.QueryAsync<BomRow>(new CommandDefinition(
            SelectBomRows + OrderBomRows + (forUpdate is null ? "" : " FOR UPDATE"),
            new { ProjectId = projectId, Kinds = kinds }, forUpdate,
            cancellationToken: cancellationToken));

    // Records compare collection properties by identity. Reading two identical snapshots
    // from JSON produces different arrays, including nested kit groups and source codes.
    private static bool SameBomRow(BomItem stored, BomItem incoming)
    {
        // 仅当下面的归一化不会改变任何字段时才直接比较。
        // 配套、套件和替代原号由 JSON 重新读出时，直接进入逐项核对，避免先做一次必然失败的整行比较。
        if (ReferenceEquals(stored.RelationAllocations, incoming.RelationAllocations)
            && ReferenceEquals(stored.EngineeringKitRelationAllocations, incoming.EngineeringKitRelationAllocations)
            && ReferenceEquals(stored.InventoryReplacementOriginalMaterialCodes, incoming.InventoryReplacementOriginalMaterialCodes)
            && ReferenceEquals(stored.ReleaseReviewTokens, incoming.ReleaseReviewTokens)
            && ReferenceEquals(stored.ReleaseReviewToken, incoming.ReleaseReviewToken)
            && ReferenceEquals(stored.ReleaseConfirmation, incoming.ReleaseConfirmation)
            && incoming.ReleaseTrackingId == incoming.Id)
            return stored == incoming;

        if (stored != incoming with
        {
            ReleaseTrackingId = incoming.Id,
            // GetBomAsync adds these after the row query. Confirmations live in their own table.
            ReleaseReviewToken = stored.ReleaseReviewToken,
            ReleaseReviewTokens = stored.ReleaseReviewTokens,
            ReleaseConfirmation = stored.ReleaseConfirmation,
            RelationAllocations = stored.RelationAllocations,
            EngineeringKitRelationAllocations = stored.EngineeringKitRelationAllocations,
            InventoryReplacementOriginalMaterialCodes = stored.InventoryReplacementOriginalMaterialCodes
        }) return false;

        return SameSequence(stored.InventoryReplacementOriginalMaterialCodes, incoming.InventoryReplacementOriginalMaterialCodes)
            && SameSequence(stored.RelationAllocations, incoming.RelationAllocations, SameAllocation)
            && SameSequence(stored.EngineeringKitRelationAllocations, incoming.EngineeringKitRelationAllocations, SameAllocation);

        static bool SameAllocation(MaterialRelationAllocation a, MaterialRelationAllocation b)
            => a == (b with { Groups = a.Groups }) && SameSequence(a.Groups, b.Groups, SameGroup);

        static bool SameGroup(MaterialRelationAllocationGroup a, MaterialRelationAllocationGroup b)
            => a == (b with { OptionIds = a.OptionIds, Options = a.Options })
                && SameSequence(a.OptionIds, b.OptionIds) && SameSequence(a.Options, b.Options);

        static bool SameSequence<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b, Func<T, T, bool>? equal = null)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null || a.Count != b.Count) return false;
            for (var i = 0; i < a.Count; i++)
            {
                var left = a[i];
                var right = b[i];
                if (ReferenceEquals(left, right)) continue;
                if (left is null || right is null || !(equal?.Invoke(left, right) ?? EqualityComparer<T>.Default.Equals(left, right)))
                    return false;
            }
            return true;
        }
    }

    public async Task<IReadOnlyList<BomItem>> ReplaceBomAsync(Guid projectId, BomKind kind, IReadOnlyList<BomItem> items, CancellationToken cancellationToken, string? expectedFingerprint = null)
    {
        items = items.Select(BomInventoryReplacement.Normalize).ToArray();
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(projectId, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ReplaceBomCoreAsync(connection, transaction, projectId, kind, items, cancellationToken, expectedFingerprint);
        await transaction.CommitAsync(cancellationToken);
        return items.OrderBy(item => item.Sequence).ToArray();
    }

    private async Task ReplaceBomCoreAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid projectId, BomKind kind, IReadOnlyList<BomItem> items, CancellationToken cancellationToken, string? expectedFingerprint)
    {
        // 同一命令按原顺序锁定有效项目及现有明细，减少竞争队列中的一次往返。
        // 项目无效时第二个语句不扫描明细。确认、版本及引用仍在此事务内核对。
        const string lockProject = "SELECT COUNT(*) FROM project WHERE id=@ProjectId AND is_active=1 FOR UPDATE;";
        const string lockBomRows = SelectBomRows
            + " AND EXISTS (SELECT 1 FROM project WHERE id=@ProjectId AND is_active=1)"
            + OrderBomRows + " FOR UPDATE";
        IEnumerable<BomRow> existingRows;
        await using (var locked = await connection.QueryMultipleAsync(new CommandDefinition(
            lockProject + lockBomRows,
            new { ProjectId = projectId, Kinds = new[] { kind.ToString() } },
            transaction, cancellationToken: cancellationToken)))
        {
            if (await locked.ReadSingleAsync<int>() != 1)
                throw new PdmNotFoundException("项目不存在或已停用。");
            existingRows = await locked.ReadAsync<BomRow>();
        }
        var existing = existingRows.ToDictionary(row => row.Id, MapBomItem);
        BomImportPlan.VerifyCurrent(expectedFingerprint, existing.Values);
        var locks = await ReadBomLocksAsync(connection, [projectId], cancellationToken, transaction);
        BomReleaseLock.EnsureUnchanged(locks, existing.Values, items);
        BomMaterialCopyWrite.Protect(existing.Values, items);
        var retainedIds = items.Select(item => item.Id).ToHashSet();
        var removedIds = existing.Keys.Where(id => !retainedIds.Contains(id)).ToArray();
        if (removedIds.Length != 0 || items.Any(row => existing.TryGetValue(row.Id, out var before)
            && (row.IsManuallyExcluded != before.IsManuallyExcluded || row.EngineeringKitReferenceId != before.EngineeringKitReferenceId)))
            await BomRelationOwnership.ProtectAsync(connection, transaction, projectId, [kind.ToString()], items, cancellationToken);
        var changed = items.Where(item => !existing.TryGetValue(item.Id, out var previous)
            || !SameBomRow(previous, item)).ToArray();
        if (removedIds.Length > 0)
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM bom_item WHERE project_id=@ProjectId AND bom_kind=@Kind AND id IN @Ids",
                new { ProjectId = projectId, Kind = kind.ToString(), Ids = removedIds }, transaction, cancellationToken: cancellationToken));
        // Vacate old sequence slots before upserts so swaps and inserts remain valid.
        var reorderedIds = changed.Where(item => existing.TryGetValue(item.Id, out var previous)
            && previous.Sequence != item.Sequence).Select(item => item.Id).ToArray();
        if (reorderedIds.Length > 0)
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE bom_item SET sequence_no=-sequence_no WHERE project_id=@ProjectId AND bom_kind=@Kind AND id IN @Ids",
                new { ProjectId = projectId, Kind = kind.ToString(), Ids = reorderedIds }, transaction, cancellationToken: cancellationToken));
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (changed is [var only] && only.Kind == kind
            && existing.TryGetValue(only.Id, out var existingItem)
            && (only.Remark != existingItem.Remark || only.Quantity != existingItem.Quantity)
            && SameBomRow(existingItem, only with { Remark = existingItem.Remark, Quantity = existingItem.Quantity }))
        {
            // 仅改数量或备注时不重写配套、套件和历史来源。行版本与复核队列在同一事务提交。
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE bom_item SET quantity=@Quantity, remark=@Remark, updated_at=@Now, row_version=row_version+1
                WHERE id=@Id AND project_id=@ProjectId AND bom_kind=@Kind;
                """ + MySqlValidationPlanRepository.QueueProjectSql,
                new { only.Id, only.Quantity, only.Remark, Now = now, ProjectId = projectId, Kind = kind.ToString() },
                transaction, cancellationToken: cancellationToken));
            return;
        }
        // Keep one transaction, but avoid one database round trip per instance.
        foreach (var batch in changed.Chunk(100))
        {
            var parameters = new DynamicParameters();
            var valueRows = new List<string>(batch.Length);
            for (var index = 0; index < batch.Length; index++)
            {
                var item = batch[index];
                parameters.Add($"Id{index}", item.Id);
                parameters.Add($"ProjectId{index}", projectId);
                parameters.Add($"Kind{index}", kind.ToString());
                parameters.Add($"Sequence{index}", item.Sequence);
                parameters.Add($"DrawingNumber{index}", item.DrawingNumber);
                parameters.Add($"Name{index}", item.Name);
                parameters.Add($"Quantity{index}", item.Quantity);
                parameters.Add($"Unit{index}", item.Unit);
                parameters.Add($"Material{index}", item.Material);
                parameters.Add($"Specification{index}", item.Specification);
                parameters.Add($"Remark{index}", item.Remark);
                parameters.Add($"Brand{index}", item.Brand);
                parameters.Add($"SurfaceTreatment{index}", item.SurfaceTreatment);
                parameters.Add($"HeatTreatment{index}", item.HeatTreatment);
                parameters.Add($"Weight{index}", item.Weight);
                parameters.Add($"IsWearPart{index}", item.IsWearPart);
                parameters.Add($"ImpactStage{index}", item.ImpactStage);
                parameters.Add($"InventoryReplacementMaterialCode{index}", item.InventoryReplacementMaterialCode);
                parameters.Add($"InventoryReplacementOriginalMaterialCodes{index}", SerializeInventoryReplacementOriginals(item));
                parameters.Add($"Revision{index}", item.Revision);
                parameters.Add($"IsComplete{index}", item.IsComplete);
                parameters.Add($"SourceDocumentId{index}", item.SourceDocumentId);
                parameters.Add($"SourceConfiguration{index}", item.SourceConfiguration);
                parameters.Add($"SourceInstancePath{index}", item.SourceInstancePath);
                parameters.Add($"ParentDrawingNumber{index}", item.ParentDrawingNumber);
                parameters.Add($"EngineeringKitReferenceId{index}", item.EngineeringKitReferenceId);
                parameters.Add($"EngineeringKitId{index}", item.EngineeringKitId);
                parameters.Add($"EngineeringKitRevisionId{index}", item.EngineeringKitRevisionId);
                parameters.Add($"EngineeringKitCode{index}", item.EngineeringKitCode);
                parameters.Add($"EngineeringKitVersionNumber{index}", item.EngineeringKitVersionNumber);
                parameters.Add($"EngineeringKitComponentId{index}", item.EngineeringKitComponentId);
                parameters.Add($"EngineeringKitComponentOptional{index}", item.EngineeringKitComponentOptional);
                parameters.Add($"RelationAllocationsJson{index}", JsonSerializer.Serialize(item.RelationAllocations, jsonOptions));
                parameters.Add($"EngineeringKitRelationAllocationsJson{index}", JsonSerializer.Serialize(item.EngineeringKitRelationAllocations, jsonOptions));
                parameters.Add($"IsSummaryQuantity{index}", item.IsSummaryQuantity);
                parameters.Add($"SourceQuantityStateJson{index}", item.SourceQuantityState is null ? null : JsonSerializer.Serialize(item.SourceQuantityState));
                parameters.Add($"MasterFilledFields{index}", (int)item.MasterFilledFields);
                parameters.Add($"CopiedFromBomItemId{index}", item.CopiedFromBomItemId);
                parameters.Add($"CopiedFromReleasePackageId{index}", item.CopiedFromReleasePackageId);
                parameters.Add($"Source{index}", item.Source);
                parameters.Add($"IsManuallyOverridden{index}", item.IsManuallyOverridden);
                parameters.Add($"IsPendingRemoval{index}", item.IsPendingRemoval);
                parameters.Add($"IsPendingClassification{index}", item.IsPendingClassification);
                parameters.Add($"IsManualUnmatched{index}", item.IsManualUnmatched);
                parameters.Add($"IsManuallyRetained{index}", item.IsManuallyRetained);
                parameters.Add($"IsManuallyExcluded{index}", item.IsManuallyExcluded);
                parameters.Add($"IsReleaseExcluded{index}", item.IsReleaseExcluded);
                parameters.Add($"ReleaseExclusionReason{index}", item.ReleaseExclusionReason);
                parameters.Add($"ReconciliationStatus{index}", item.ReconciliationStatus);
                parameters.Add($"ReconciliationNote{index}", item.ReconciliationNote);
                parameters.Add($"ReconciliationUpdatedBy{index}", item.ReconciliationUpdatedBy);
                parameters.Add($"ReconciliationUpdatedAt{index}", item.ReconciliationUpdatedAt?.UtcDateTime);
                parameters.Add($"DeletedAt{index}", item.DeletedAt?.UtcDateTime);
                parameters.Add($"DeletedBy{index}", item.DeletedBy);
                parameters.Add($"DeleteReason{index}", item.DeleteReason);
                parameters.Add($"PropertyWritebackStatus{index}", item.PropertyWritebackStatus?.ToString());
                parameters.Add($"Now{index}", now);
                valueRows.Add($"(@Id{index},@ProjectId{index},@Kind{index},@Sequence{index},@DrawingNumber{index},@Name{index},@Quantity{index},@Unit{index},@Material{index},@Specification{index},@Remark{index},@Brand{index},@SurfaceTreatment{index},@HeatTreatment{index},@Weight{index},@IsWearPart{index},@ImpactStage{index},@InventoryReplacementMaterialCode{index},@InventoryReplacementOriginalMaterialCodes{index},@Revision{index},@IsComplete{index},@SourceDocumentId{index},@SourceConfiguration{index},@SourceInstancePath{index},@ParentDrawingNumber{index},@EngineeringKitReferenceId{index},@EngineeringKitId{index},@EngineeringKitRevisionId{index},@EngineeringKitCode{index},@EngineeringKitVersionNumber{index},@EngineeringKitComponentId{index},@EngineeringKitComponentOptional{index},@RelationAllocationsJson{index},@EngineeringKitRelationAllocationsJson{index},@IsSummaryQuantity{index},@SourceQuantityStateJson{index},@MasterFilledFields{index},@CopiedFromBomItemId{index},@CopiedFromReleasePackageId{index},@Source{index},@IsManuallyOverridden{index},@IsPendingRemoval{index},@IsPendingClassification{index},@IsManualUnmatched{index},@IsManuallyRetained{index},@IsManuallyExcluded{index},@IsReleaseExcluded{index},@ReleaseExclusionReason{index},@ReconciliationStatus{index},@ReconciliationNote{index},@ReconciliationUpdatedBy{index},@ReconciliationUpdatedAt{index},@DeletedAt{index},@DeletedBy{index},@DeleteReason{index},@PropertyWritebackStatus{index},1,@Now{index})");
            }
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO bom_item(id,project_id,bom_kind,sequence_no,drawing_number,name,quantity,unit,material,specification,remark,brand,surface_treatment,heat_treatment,weight,is_wear_part,impact_stage,inventory_replacement_material_code,inventory_replacement_original_material_codes,revision_label,is_complete,source_document_id,source_configuration,source_instance_path,parent_drawing_number,engineering_kit_reference_id,engineering_kit_id,engineering_kit_revision_id,engineering_kit_code,engineering_kit_version_no,engineering_kit_component_id,engineering_kit_component_optional,relation_allocations_json,engineering_kit_relation_allocations_json,is_summary_quantity,source_quantity_state_json,master_filled_fields,copied_from_bom_item_id,copied_from_release_package_id,item_source,is_manually_overridden,is_pending_removal,is_pending_classification,is_manual_unmatched,is_manually_retained,is_manually_excluded,is_release_excluded,release_exclusion_reason,reconciliation_status,reconciliation_note,reconciliation_updated_by,reconciliation_updated_at,deleted_at,deleted_by,delete_reason,property_writeback_status,row_version,updated_at) VALUES" + string.Join(",", valueRows)
                    + " ON DUPLICATE KEY UPDATE project_id=VALUES(project_id),bom_kind=VALUES(bom_kind),sequence_no=VALUES(sequence_no),drawing_number=VALUES(drawing_number),name=VALUES(name),quantity=VALUES(quantity),unit=VALUES(unit),material=VALUES(material),specification=VALUES(specification),remark=VALUES(remark),brand=VALUES(brand),surface_treatment=VALUES(surface_treatment),heat_treatment=VALUES(heat_treatment),weight=VALUES(weight),is_wear_part=VALUES(is_wear_part),impact_stage=VALUES(impact_stage),inventory_replacement_material_code=VALUES(inventory_replacement_material_code),inventory_replacement_original_material_codes=VALUES(inventory_replacement_original_material_codes),revision_label=VALUES(revision_label),is_complete=VALUES(is_complete),source_document_id=VALUES(source_document_id),source_configuration=VALUES(source_configuration),source_instance_path=VALUES(source_instance_path),parent_drawing_number=VALUES(parent_drawing_number),engineering_kit_reference_id=VALUES(engineering_kit_reference_id),engineering_kit_id=VALUES(engineering_kit_id),engineering_kit_revision_id=VALUES(engineering_kit_revision_id),engineering_kit_code=VALUES(engineering_kit_code),engineering_kit_version_no=VALUES(engineering_kit_version_no),engineering_kit_component_id=VALUES(engineering_kit_component_id),engineering_kit_component_optional=VALUES(engineering_kit_component_optional),relation_allocations_json=VALUES(relation_allocations_json),engineering_kit_relation_allocations_json=VALUES(engineering_kit_relation_allocations_json),is_summary_quantity=VALUES(is_summary_quantity),source_quantity_state_json=VALUES(source_quantity_state_json),master_filled_fields=VALUES(master_filled_fields),copied_from_bom_item_id=VALUES(copied_from_bom_item_id),copied_from_release_package_id=VALUES(copied_from_release_package_id),item_source=VALUES(item_source),is_manually_overridden=VALUES(is_manually_overridden),is_pending_removal=VALUES(is_pending_removal),is_pending_classification=VALUES(is_pending_classification),is_manual_unmatched=VALUES(is_manual_unmatched),is_manually_retained=VALUES(is_manually_retained),is_manually_excluded=VALUES(is_manually_excluded),is_release_excluded=VALUES(is_release_excluded),release_exclusion_reason=VALUES(release_exclusion_reason),reconciliation_status=VALUES(reconciliation_status),reconciliation_note=VALUES(reconciliation_note),reconciliation_updated_by=VALUES(reconciliation_updated_by),reconciliation_updated_at=VALUES(reconciliation_updated_at),deleted_at=VALUES(deleted_at),deleted_by=VALUES(deleted_by),delete_reason=VALUES(delete_reason),property_writeback_status=VALUES(property_writeback_status),row_version=row_version+1,updated_at=VALUES(updated_at)",
                parameters, transaction, cancellationToken: cancellationToken));
        }
        if (changed.Length != 0 || removedIds.Length != 0)
            await MySqlValidationPlanRepository.QueueProjectAsync(connection, transaction, projectId, cancellationToken);
    }

    internal static (BomItem[] Changed, Guid[] Reordered) PlanRecycleWrites(BomItem[] lockedRows, BomItem[] incoming)
    {
        var existing = lockedRows.ToDictionary(item => item.Id);
        if (incoming.Length != existing.Count || incoming.Any(item => !existing.TryGetValue(item.Id, out var previous)
            || previous.Kind != item.Kind || previous.ProjectId != item.ProjectId))
            throw new PdmConflictException("BOM 的物料或分类已变化，请刷新后重新选择物料。");
        var changed = incoming.Where(item => !SameBomRow(existing[item.Id], item)).ToArray();
        var reordered = changed.Where(item => existing[item.Id].Sequence != item.Sequence).Select(item => item.Id).ToArray();
        return (changed, reordered);
    }

    public async Task ApplyBomBatchAsync(Guid projectId, IReadOnlyList<BomItem> standardItems, IReadOnlyList<BomItem> nonStandardItems, IReadOnlyList<BomItem> unclassifiedItems, IReadOnlyList<BomItem> electricalItems, IReadOnlyList<BomItem> virtualItems, IReadOnlyList<BomItem> componentDrawingItems, IReadOnlyList<CadPropertyWriteback> writebacks, IReadOnlyList<AuditEntry> auditEntries, CancellationToken cancellationToken, IReadOnlySet<Guid>? explicitlyRemovedItems = null, ArchiveBomWrite? archive = null, IReadOnlySet<BomKind>? affectedKinds = null, MaterialRelationBomWrite? relationWrite = null, IReadOnlyList<BomItem>? expectedRows = null)
    {
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(projectId, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM project WHERE id=@ProjectId AND is_active=1 FOR UPDATE",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        if (exists != 1) throw new PdmNotFoundException("项目不存在或已停用。");

        var kinds = archive is not null ? MechanicalKinds
            : affectedKinds is null ? WorkingKinds : affectedKinds.Select(kind => kind.ToString()).ToArray();
        var locks = await ReadBomLocksAsync(connection, [projectId], cancellationToken, transaction);
        var lockedRows = expectedRows is not null || relationWrite is not null || locks.Count > 0
            ? (await ReadBomRowsAsync(connection, projectId, kinds, cancellationToken, transaction)).Select(MapBomItem).ToArray()
            : null;
        if (expectedRows is not null)
            BomSummaryProjection.VerifyBatch(expectedRows, affectedKinds, lockedRows!);
        if (relationWrite is not null)
        {
            relationWrite.CheckBom(lockedRows!);
            var templates = relationWrite.Templates.Count == 0 ? new Dictionary<Guid,long>() :
                (await connection.QueryAsync<(Guid Id, long Version)>(new CommandDefinition(
                    "SELECT id,row_version FROM material_relation_template WHERE id IN @Ids ORDER BY id FOR UPDATE",
                    new { Ids = relationWrite.Templates.Keys.ToArray() }, transaction, cancellationToken: cancellationToken)))
                    .ToDictionary(row => row.Id, row => row.Version);
            relationWrite.CheckRelations(
                await MySqlMaterialRelationRepository.ReadSelectionsAsync(connection, transaction, projectId, cancellationToken),
                await MySqlMaterialRelationRepository.ReadReviewsAsync(connection, transaction, projectId, cancellationToken), templates);
        }
        if (archive is not null)
        {
            var snapshotId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
                "SELECT reference_snapshot_id FROM project_reference_root WHERE project_id=@ProjectId FOR UPDATE",
                new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
            var versions = (await connection.QueryAsync<(Guid Id, long Version)>(new CommandDefinition(
                "SELECT id,row_version FROM bom_item WHERE project_id=@ProjectId AND bom_kind IN @Kinds FOR UPDATE",
                new { ProjectId = projectId, Kinds = kinds }, transaction, cancellationToken: cancellationToken))).AsList();
            archive.Check(snapshotId, locks, archive.Source.Versions is { } expected && versions.Count == expected.Count
                && versions.All(row => expected.TryGetValue(row.Id, out var version) && version == row.Version));
            electricalItems = [];
        }
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var allItems = standardItems.Concat(nonStandardItems).Concat(unclassifiedItems).Concat(electricalItems).Concat(virtualItems)
            .Concat(componentDrawingItems).Where(item => archive is not null || affectedKinds is null || affectedKinds.Contains(item.Kind))
            .Select(BomInventoryReplacement.Normalize).ToArray();
        if (allItems.Select(item => item.Id).Distinct().Count() != allItems.Length)
            throw new PdmConflictException("同一BOM对账批次中存在重复物料标识，已取消更新。");
        var copies = kinds.Contains(nameof(BomKind.NonStandard))
            ? lockedRows?.Where(row => row.CopiedFromBomItemId.HasValue) ?? (await connection.QueryAsync<BomRow>(new CommandDefinition(
                "SELECT * FROM bom_item WHERE project_id=@ProjectId AND copied_from_bom_item_id IS NOT NULL FOR UPDATE",
                new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken))).Select(MapBomItem)
            : Enumerable.Empty<BomItem>();
        if (locks.Count > 0)
        {
            var conflict = BomReleaseLock.FirstConflict(locks, lockedRows!, allItems);
            if (conflict is not null)
            {
                if (archive is not null) throw new ArchiveBomDeferredException(conflict);
                throw BomReleaseLock.Conflict();
            }
        }
        BomMaterialCopyWrite.Protect(copies, allItems);
        if (relationWrite is null)
            await BomRelationOwnership.ProtectAsync(connection, transaction, projectId, kinds, allItems, cancellationToken);
        // Recycling never adds or removes physical rows. Only vacate sequence slots which
        // actually move, otherwise a no-op upsert changes row_version and updated_at.
        if (expectedRows is not null && lockedRows is not null && affectedKinds is { Count: > 0 }
            && archive is null && relationWrite is null && writebacks.Count == 0
            && auditEntries is [{ Action: "bom.batch-delete" or "bom.batch-restore" }])
        {
            var (changed, reordered) = PlanRecycleWrites(lockedRows, allItems);
            if (reordered.Length > 0)
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE bom_item SET sequence_no=-sequence_no WHERE project_id=@ProjectId AND bom_kind IN @Kinds AND id IN @Ids",
                    new { ProjectId = projectId, Kinds = kinds, Ids = reordered }, transaction, cancellationToken: cancellationToken));
            foreach (var item in changed)
                await WriteBomItemAsync(connection, transaction, projectId, item, now, true, cancellationToken);
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE bom_item SET sequence_no=-sequence_no WHERE project_id=@ProjectId AND bom_kind IN @Kinds",
                new { ProjectId = projectId, Kinds = kinds }, transaction, cancellationToken: cancellationToken));
            foreach (var item in allItems)
                await WriteBomItemAsync(connection, transaction, projectId, item, now, true, cancellationToken);

            var retainedIds = allItems.Select(item => item.Id).ToArray();
            var deleteSql = retainedIds.Length == 0
                ? "DELETE FROM bom_item WHERE project_id=@ProjectId AND bom_kind IN @Kinds"
                : "DELETE FROM bom_item WHERE project_id=@ProjectId AND bom_kind IN @Kinds AND id NOT IN @RetainedIds";
            await connection.ExecuteAsync(new CommandDefinition(
                deleteSql,
                new { ProjectId = projectId, RetainedIds = retainedIds, Kinds = kinds }, transaction, cancellationToken: cancellationToken));
        }

        if (relationWrite is not null)
        {
            foreach (var (mainId, selections) in relationWrite.Selections)
                await MySqlMaterialRelationRepository.WriteSelectionsAsync(connection, transaction, projectId, mainId, selections, cancellationToken);
            foreach (var (mainId, reviews) in relationWrite.Reviews)
                await MySqlMaterialRelationRepository.WriteReviewsAsync(connection, transaction, projectId, mainId, reviews, cancellationToken);
        }
        if ((archive?.Drafts ?? relationWrite?.Drafts) is { } drafts)
        {
            var actor = archive?.Actor ?? relationWrite!.Actor;
            var project = await FindProjectAsync(connection, transaction, projectId, cancellationToken)
                ?? throw new PdmNotFoundException("项目不存在。");
            foreach (var draft in drafts)
            {
                await SaveBomDraftCoreAsync(connection, transaction, project, draft.Kind, draft.Items, actor, cancellationToken);
                if (draft.ClearEmptyDeclaration)
                    await WriteEmptyDeclarationAsync(connection, transaction, projectId, draft.Kind, false, actor, cancellationToken);
            }
        }

        foreach (var request in writebacks)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE cad_property_writeback SET status='Superseded',completed_at=@Now WHERE bom_item_id=@BomItemId AND status IN ('Pending','InProgress')",
                new { request.BomItemId, Now = now }, transaction, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO cad_property_writeback(id,project_id,bom_item_id,source_document_id,source_configuration,expected_version_id,expected_revision,property_payload,status,requested_by,requested_at) VALUES(@Id,@ProjectId,@BomItemId,@SourceDocumentId,@SourceConfiguration,@ExpectedVersionId,@ExpectedRevision,@PropertyPayload,@Status,@RequestedBy,@RequestedAt)",
                new { request.Id, request.ProjectId, request.BomItemId, request.SourceDocumentId, request.SourceConfiguration, request.ExpectedVersionId, request.ExpectedRevision, PropertyPayload = JsonSerializer.Serialize(request.Properties, jsonOptions), Status = request.Status.ToString(), request.RequestedBy, RequestedAt = request.RequestedAt.UtcDateTime },
                transaction, cancellationToken: cancellationToken));
        }

        foreach (var entry in auditEntries)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json) VALUES(@Id,@OccurredAt,@Actor,@Action,@EntityType,@EntityId,@DetailJson)",
                new { entry.Id, OccurredAt = entry.OccurredAt.UtcDateTime, entry.Actor, entry.Action, entry.EntityType, entry.EntityId, DetailJson = JsonSerializer.Serialize(new { detail = entry.Detail }, jsonOptions) },
                transaction, cancellationToken: cancellationToken));
        }
        await MySqlValidationPlanRepository.QueueProjectAsync(connection, transaction, projectId, cancellationToken);
        if (archive?.DeferredFollowup is { } pending)
            await QueueDeferredBomAsync(connection, transaction, pending, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private Task WriteBomItemAsync(DbConnection connection, DbTransaction transaction, Guid projectId,
        BomItem item, DateTime now, bool updateExisting, CancellationToken cancellationToken)
    {
        const string insert = "INSERT INTO bom_item(id,project_id,bom_kind,sequence_no,drawing_number,name,quantity,unit,material,specification,remark,brand,surface_treatment,heat_treatment,weight,is_wear_part,impact_stage,inventory_replacement_material_code,inventory_replacement_original_material_codes,revision_label,is_complete,source_document_id,source_configuration,source_instance_path,parent_drawing_number,engineering_kit_reference_id,engineering_kit_id,engineering_kit_revision_id,engineering_kit_code,engineering_kit_version_no,engineering_kit_component_id,engineering_kit_component_optional,relation_allocations_json,engineering_kit_relation_allocations_json,is_summary_quantity,source_quantity_state_json,master_filled_fields,copied_from_bom_item_id,copied_from_release_package_id,item_source,is_manually_overridden,is_pending_removal,is_pending_classification,is_manual_unmatched,is_manually_retained,is_manually_excluded,is_release_excluded,release_exclusion_reason,reconciliation_status,reconciliation_note,reconciliation_updated_by,reconciliation_updated_at,deleted_at,deleted_by,delete_reason,property_writeback_status,row_version,updated_at) VALUES(@Id,@ProjectId,@Kind,@Sequence,@DrawingNumber,@Name,@Quantity,@Unit,@Material,@Specification,@Remark,@Brand,@SurfaceTreatment,@HeatTreatment,@Weight,@IsWearPart,@ImpactStage,@InventoryReplacementMaterialCode,@InventoryReplacementOriginalMaterialCodes,@Revision,@IsComplete,@SourceDocumentId,@SourceConfiguration,@SourceInstancePath,@ParentDrawingNumber,@EngineeringKitReferenceId,@EngineeringKitId,@EngineeringKitRevisionId,@EngineeringKitCode,@EngineeringKitVersionNumber,@EngineeringKitComponentId,@EngineeringKitComponentOptional,@RelationAllocationsJson,@EngineeringKitRelationAllocationsJson,@IsSummaryQuantity,@SourceQuantityStateJson,@MasterFilledFields,@CopiedFromBomItemId,@CopiedFromReleasePackageId,@Source,@IsManuallyOverridden,@IsPendingRemoval,@IsPendingClassification,@IsManualUnmatched,@IsManuallyRetained,@IsManuallyExcluded,@IsReleaseExcluded,@ReleaseExclusionReason,@ReconciliationStatus,@ReconciliationNote,@ReconciliationUpdatedBy,@ReconciliationUpdatedAt,@DeletedAt,@DeletedBy,@DeleteReason,@PropertyWritebackStatus,1,@Now)";
        const string update = " ON DUPLICATE KEY UPDATE project_id=@ProjectId,bom_kind=@Kind,sequence_no=@Sequence,drawing_number=@DrawingNumber,name=@Name,quantity=@Quantity,unit=@Unit,material=@Material,specification=@Specification,remark=@Remark,brand=@Brand,surface_treatment=@SurfaceTreatment,heat_treatment=@HeatTreatment,weight=@Weight,is_wear_part=@IsWearPart,impact_stage=@ImpactStage,inventory_replacement_material_code=@InventoryReplacementMaterialCode,inventory_replacement_original_material_codes=@InventoryReplacementOriginalMaterialCodes,revision_label=@Revision,is_complete=@IsComplete,source_document_id=@SourceDocumentId,source_configuration=@SourceConfiguration,source_instance_path=@SourceInstancePath,parent_drawing_number=@ParentDrawingNumber,engineering_kit_reference_id=@EngineeringKitReferenceId,engineering_kit_id=@EngineeringKitId,engineering_kit_revision_id=@EngineeringKitRevisionId,engineering_kit_code=@EngineeringKitCode,engineering_kit_version_no=@EngineeringKitVersionNumber,engineering_kit_component_id=@EngineeringKitComponentId,engineering_kit_component_optional=@EngineeringKitComponentOptional,relation_allocations_json=@RelationAllocationsJson,engineering_kit_relation_allocations_json=@EngineeringKitRelationAllocationsJson,is_summary_quantity=@IsSummaryQuantity,source_quantity_state_json=@SourceQuantityStateJson,master_filled_fields=@MasterFilledFields,copied_from_bom_item_id=@CopiedFromBomItemId,copied_from_release_package_id=@CopiedFromReleasePackageId,item_source=@Source,is_manually_overridden=@IsManuallyOverridden,is_pending_removal=@IsPendingRemoval,is_pending_classification=@IsPendingClassification,is_manual_unmatched=@IsManualUnmatched,is_manually_retained=@IsManuallyRetained,is_manually_excluded=@IsManuallyExcluded,is_release_excluded=@IsReleaseExcluded,release_exclusion_reason=@ReleaseExclusionReason,reconciliation_status=@ReconciliationStatus,reconciliation_note=@ReconciliationNote,reconciliation_updated_by=@ReconciliationUpdatedBy,reconciliation_updated_at=@ReconciliationUpdatedAt,deleted_at=@DeletedAt,deleted_by=@DeletedBy,delete_reason=@DeleteReason,property_writeback_status=@PropertyWritebackStatus,row_version=row_version+1,updated_at=@Now";
        return connection.ExecuteAsync(new CommandDefinition(updateExisting ? insert + update : insert,
            new { item.Id, ProjectId = projectId, Kind = item.Kind.ToString(), item.Sequence, item.DrawingNumber, item.Name, item.Quantity, item.Unit, item.Material, item.Specification, item.Remark, item.Brand, item.SurfaceTreatment, item.HeatTreatment, item.Weight, item.IsWearPart, item.ImpactStage, item.InventoryReplacementMaterialCode, InventoryReplacementOriginalMaterialCodes = SerializeInventoryReplacementOriginals(item), Revision = item.Revision, item.IsComplete, item.SourceDocumentId, item.SourceConfiguration, item.SourceInstancePath, item.ParentDrawingNumber, item.EngineeringKitReferenceId, item.EngineeringKitId, item.EngineeringKitRevisionId, item.EngineeringKitCode, item.EngineeringKitVersionNumber, item.EngineeringKitComponentId, item.EngineeringKitComponentOptional, RelationAllocationsJson = JsonSerializer.Serialize(item.RelationAllocations, jsonOptions), EngineeringKitRelationAllocationsJson = JsonSerializer.Serialize(item.EngineeringKitRelationAllocations, jsonOptions), item.IsSummaryQuantity, SourceQuantityStateJson = item.SourceQuantityState is null ? null : JsonSerializer.Serialize(item.SourceQuantityState), MasterFilledFields = (int)item.MasterFilledFields, item.CopiedFromBomItemId, item.CopiedFromReleasePackageId, item.Source, item.IsManuallyOverridden, item.IsPendingRemoval, item.IsPendingClassification, item.IsManualUnmatched, item.IsManuallyRetained, item.IsManuallyExcluded, item.IsReleaseExcluded, item.ReleaseExclusionReason, item.ReconciliationStatus, item.ReconciliationNote, item.ReconciliationUpdatedBy, ReconciliationUpdatedAt = item.ReconciliationUpdatedAt?.UtcDateTime, DeletedAt = item.DeletedAt?.UtcDateTime, item.DeletedBy, item.DeleteReason, PropertyWritebackStatus = item.PropertyWritebackStatus?.ToString(), Now = now },
            transaction, cancellationToken: cancellationToken));
    }

    public async Task<BomItem?> FindBomItemAsync(Guid projectId, Guid itemId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<BomRow>(new CommandDefinition(
            "SELECT id,project_id,bom_kind,sequence_no,drawing_number,name,quantity,unit,material,specification,remark,brand,surface_treatment,heat_treatment,weight,is_wear_part,impact_stage,inventory_replacement_material_code,inventory_replacement_original_material_codes,revision_label,is_complete,source_document_id,source_configuration,source_instance_path,parent_drawing_number,engineering_kit_reference_id,engineering_kit_id,engineering_kit_revision_id,engineering_kit_code,engineering_kit_version_no,engineering_kit_component_id,engineering_kit_component_optional,relation_allocations_json,engineering_kit_relation_allocations_json,is_summary_quantity,source_quantity_state_json,master_filled_fields,copied_from_bom_item_id,copied_from_release_package_id,item_source,is_manually_overridden,is_pending_removal,is_pending_classification,is_manual_unmatched,is_manually_retained,is_manually_excluded,is_release_excluded,release_exclusion_reason,reconciliation_status,reconciliation_note,reconciliation_updated_by,reconciliation_updated_at,deleted_at,deleted_by,delete_reason,property_writeback_status FROM bom_item WHERE project_id=@ProjectId AND id=@ItemId",
            new { ProjectId = projectId, ItemId = itemId }, cancellationToken: cancellationToken));
        return row is null ? null : MapBomItem(row);
    }

    internal static async Task CheckReviewRowsAsync(System.Data.IDbConnection connection, System.Data.IDbTransaction transaction,
        Guid projectId, IReadOnlyCollection<Guid> ids, CancellationToken ct, Guid? publishingPackage = null,
        IReadOnlyList<BomItem>? expectedRows = null)
    {
        await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("SELECT id FROM project WHERE id=@projectId FOR UPDATE",
            new { projectId }, transaction, cancellationToken: ct));
        var locks = await ReadBomLocksAsync(connection, [projectId], ct, transaction);
        if (locks.Count == 0 && expectedRows is null) return;
        var rows = await connection.QueryAsync<BomRow>(new CommandDefinition(
            "SELECT * FROM bom_item WHERE project_id=@projectId AND id IN @ids FOR UPDATE", new { projectId, ids },
            transaction, cancellationToken: ct));
        var current = rows.Select(MapBomItem).ToArray();
        BomReleaseLock.EnsureAvailable(locks, current, publishingPackage);
        if (expectedRows is not null) BomLinkTargets.Verify(ids.Count, expectedRows, current);
    }

    public async Task<BomItem> UpdateBomMaterialCodeAsync(Guid projectId, Guid itemId, string materialCode, CancellationToken cancellationToken, Guid? publishingPackage = null, BomItem? expectedItem = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await WriteBomMaterialCodeAsync(connection, transaction, projectId, itemId, materialCode, cancellationToken, publishingPackage, expectedItem);
        await transaction.CommitAsync(cancellationToken);
        return await FindBomItemAsync(projectId, itemId, cancellationToken) ?? throw new PdmNotFoundException("BOM物料不存在。");
    }

    internal static async Task WriteBomMaterialCodeAsync(MySqlConnection connection, MySqlTransaction transaction,
        Guid projectId, Guid itemId, string materialCode, CancellationToken cancellationToken, Guid? publishingPackage, BomItem? expectedItem)
    {
        await CheckReviewRowsAsync(connection, transaction, projectId, [itemId], cancellationToken, publishingPackage,
            expectedItem is null ? null : [expectedItem]);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE bom_item SET
                inventory_replacement_original_material_codes=CASE WHEN bom_kind IN ('Standard', 'Electrical')
                    AND BINARY UPPER(TRIM(inventory_replacement_material_code))=BINARY UPPER(TRIM(drawing_number))
                    AND BINARY UPPER(TRIM(inventory_replacement_material_code))=BINARY UPPER(@MaterialCode)
                    THEN inventory_replacement_original_material_codes ELSE NULL END,
                inventory_replacement_material_code=CASE WHEN bom_kind IN ('Standard', 'Electrical')
                    AND BINARY UPPER(TRIM(inventory_replacement_material_code))=BINARY UPPER(TRIM(drawing_number))
                    AND BINARY UPPER(TRIM(inventory_replacement_material_code))=BINARY UPPER(@MaterialCode)
                    THEN inventory_replacement_material_code ELSE NULL END,
                drawing_number=@MaterialCode,property_writeback_status=CASE WHEN source_document_id IS NULL OR copied_from_bom_item_id IS NOT NULL OR bom_kind='Electrical' THEN property_writeback_status ELSE 'Pending' END,
                row_version=row_version+1,updated_at=UTC_TIMESTAMP(6)
            WHERE project_id=@ProjectId AND id=@ItemId
              AND (copied_from_bom_item_id IS NULL OR (@MaterialCode<>'' AND (drawing_number='' OR BINARY drawing_number=BINARY @MaterialCode)))
            """,
            new { ProjectId = projectId, ItemId = itemId, MaterialCode = materialCode.Trim() }, transaction, cancellationToken: cancellationToken));
        if (affected != 1)
        {
            var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM bom_item WHERE project_id=@projectId AND id=@itemId",
                new { projectId, itemId }, transaction, cancellationToken: cancellationToken));
            if (exists == 1) throw new PdmConflictException("非标件副本已有独立料号，不能清空或替换。");
            throw new PdmNotFoundException("BOM物料不存在。");
        }
        await MySqlValidationPlanRepository.QueueProjectAsync(connection, transaction, projectId, cancellationToken);
    }

    public async Task<BomItem> UpdateBomReconciliationAsync(
        Guid projectId,
        Guid itemId,
        string? status,
        string? note,
        string? updatedBy,
        DateTimeOffset? updatedAt,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE bom_item SET reconciliation_status=@Status,reconciliation_note=@Note,reconciliation_updated_by=@UpdatedBy,reconciliation_updated_at=@UpdatedAt,row_version=row_version+1,updated_at=UTC_TIMESTAMP(6) WHERE project_id=@ProjectId AND id=@ItemId",
            new { ProjectId = projectId, ItemId = itemId, Status = status, Note = note, UpdatedBy = updatedBy, UpdatedAt = updatedAt?.UtcDateTime }, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmNotFoundException("BOM物料不存在。");
        return await FindBomItemAsync(projectId, itemId, cancellationToken) ?? throw new PdmNotFoundException("BOM物料不存在。");
    }

    public async Task<CadPropertyWriteback> EnqueueCadPropertyWritebackAsync(CadPropertyWriteback request, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM bom_item WHERE id=@BomItemId FOR UPDATE",
            new { request.BomItemId }, transaction, cancellationToken: cancellationToken));
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE cad_property_writeback SET status='Superseded',completed_at=@Now WHERE bom_item_id=@BomItemId AND source_document_id=@SourceDocumentId AND status IN ('Pending','InProgress')",
            new { request.BomItemId, request.SourceDocumentId, Now = now }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO cad_property_writeback(id,project_id,bom_item_id,source_document_id,source_configuration,expected_version_id,expected_revision,property_payload,status,requested_by,requested_at) VALUES(@Id,@ProjectId,@BomItemId,@SourceDocumentId,@SourceConfiguration,@ExpectedVersionId,@ExpectedRevision,@PropertyPayload,@Status,@RequestedBy,@RequestedAt)",
            new { request.Id, request.ProjectId, request.BomItemId, request.SourceDocumentId, request.SourceConfiguration, request.ExpectedVersionId, request.ExpectedRevision, PropertyPayload = JsonSerializer.Serialize(request.Properties, jsonOptions), Status = request.Status.ToString(), request.RequestedBy, RequestedAt = request.RequestedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE bom_item SET property_writeback_status='Pending',updated_at=@Now WHERE id=@BomItemId",
            new { request.BomItemId, Now = now }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return request;
    }

    public async Task<IReadOnlyList<CadPropertyWriteback>> ListCadPropertyWritebacksAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<CadPropertyWritebackRow>(new CommandDefinition(
            "SELECT id,project_id,bom_item_id,source_document_id,source_configuration,expected_version_id,expected_revision,property_payload,status,requested_by,requested_at,started_at,completed_at,result_version_id,last_error FROM cad_property_writeback WHERE project_id=@ProjectId ORDER BY requested_at DESC",
            new { ProjectId = projectId }, cancellationToken: cancellationToken));
        return rows.Select(MapCadPropertyWriteback).ToArray();
    }

    public async Task<CadPropertyWriteback?> FindCadPropertyWritebackAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<CadPropertyWritebackRow>(new CommandDefinition(
            "SELECT id,project_id,bom_item_id,source_document_id,source_configuration,expected_version_id,expected_revision,property_payload,status,requested_by,requested_at,started_at,completed_at,result_version_id,last_error FROM cad_property_writeback WHERE id=@Id",
            new { Id = id }, cancellationToken: cancellationToken));
        return row is null ? null : MapCadPropertyWriteback(row);
    }

    public async Task<IReadOnlyList<CadPropertyWritebackVersion>> ListCadPropertyWritebackVersionsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<CadPropertyWritebackVersion>(new CommandDefinition(
            """
            SELECT w.source_document_id AS DocumentId, v.id AS VersionId, v.revision_label AS Revision
            FROM cad_property_writeback w
            INNER JOIN document_version v ON v.id = w.result_version_id
            WHERE w.project_id=@ProjectId AND w.status='Succeeded' AND w.result_version_id IS NOT NULL
            """,
            new { ProjectId = projectId }, cancellationToken: cancellationToken));
        return rows.ToArray();
    }

    public async Task<CadPropertyWriteback> UpdateCadPropertyWritebackAsync(Guid id, CadPropertyWritebackStatus status, Guid? resultVersionId, string? error, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var bomItemId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT bom_item_id FROM cad_property_writeback WHERE id=@Id",
            new { Id = id }, cancellationToken: cancellationToken));
        if (bomItemId is null) throw new PdmNotFoundException("属性写回任务不存在。");
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM bom_item WHERE id=@BomItemId FOR UPDATE",
            new { BomItemId = bomItemId.Value }, transaction, cancellationToken: cancellationToken));
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE cad_property_writeback SET status=@Status,started_at=CASE WHEN @Status='InProgress' THEN COALESCE(started_at,@Now) ELSE started_at END,completed_at=CASE WHEN @Status IN ('Succeeded','Conflict','Failed','Superseded') THEN @Now ELSE NULL END,result_version_id=@ResultVersionId,last_error=@Error WHERE id=@Id AND status IN ('Pending','InProgress')",
            new { Id = id, Status = status.ToString(), ResultVersionId = resultVersionId, Error = error, Now = now }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("属性写回任务已结束或不存在，请刷新后重试。");
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE bom_item b
            INNER JOIN cad_property_writeback current_task ON current_task.bom_item_id=b.id AND current_task.id=@Id
            SET b.property_writeback_status=CASE
                WHEN EXISTS(SELECT 1 FROM cad_property_writeback pending WHERE pending.bom_item_id=b.id AND pending.status IN ('Pending','InProgress')) THEN 'Pending'
                WHEN EXISTS(SELECT 1 FROM cad_property_writeback failed WHERE failed.bom_item_id=b.id AND failed.status IN ('Conflict','Failed')) THEN 'Failed'
                ELSE @Status END,
                b.updated_at=@Now
            """,
            new { Id = id, Status = status.ToString(), Now = now }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindCadPropertyWritebackAsync(id, cancellationToken) ?? throw new PdmNotFoundException("属性写回任务不存在。");
    }

    public async Task<IReadOnlyList<BomEmptyDeclaration>> GetBomEmptyDeclarationsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<BomEmptyDeclarationRow>(new CommandDefinition(
            "SELECT bom_kind,declared_empty,updated_by,updated_at FROM project_bom_empty_declaration WHERE project_id=@ProjectId",
            new { ProjectId = projectId }, cancellationToken: cancellationToken));
        return rows.Select(row => new BomEmptyDeclaration(Enum.Parse<BomKind>(row.BomKind), row.DeclaredEmpty, row.UpdatedBy, AsNullableUtc(row.UpdatedAt))).ToArray();
    }

    public async Task<BomEmptyDeclaration> SetBomEmptyDeclarationAsync(Guid projectId, BomKind kind, bool declaredEmpty, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await WriteEmptyDeclarationAsync(connection, null, projectId, kind, declaredEmpty, actor, cancellationToken);
    }

    private async Task<BomEmptyDeclaration> WriteEmptyDeclarationAsync(DbConnection connection, DbTransaction? transaction,
        Guid projectId, BomKind kind, bool declaredEmpty, string actor, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO project_bom_empty_declaration(project_id,bom_kind,declared_empty,updated_by,updated_at)
            VALUES(@ProjectId,@Kind,@DeclaredEmpty,@Actor,@Now)
            ON DUPLICATE KEY UPDATE declared_empty=VALUES(declared_empty),updated_by=VALUES(updated_by),updated_at=VALUES(updated_at)
            """,
            new { ProjectId = projectId, Kind = kind.ToString(), DeclaredEmpty = declaredEmpty, Actor = actor, Now = now.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        return new BomEmptyDeclaration(kind, declaredEmpty, actor, now);
    }

    public async Task<IReadOnlyList<PreviewPackageHeader>> ListPreviewPackageHeadersAsync(Guid[] projectIds, CancellationToken ct)
    {
        if (projectIds.Length == 0) return [];
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<(Guid Id, Guid ProjectId, string Number, string State, string PreviewState, int Count, DateTime Created)>(
            new CommandDefinition("""
                SELECT id,project_id,package_number,state,COALESCE(preview_state,'None'),
                    CASE WHEN release_scope='NonStandardLongLead' THEN COALESCE(JSON_LENGTH(drawing_review_json,'$.items'),drawing_document_count)
                        ELSE drawing_document_count END,created_at
                FROM release_package WHERE project_id IN @Ids AND state IN ('Published','Publishing')
                  AND (release_scope IN ('NonStandardLongLead','NonStandardWithDrawing','NonStandardSupplement')
                    OR (release_scope='LegacyCombined' AND locks_documents=1))
                ORDER BY created_at DESC
                """, new { Ids = projectIds }, cancellationToken: ct));
        return rows.Select(row => new PreviewPackageHeader(row.Id, row.ProjectId, row.Number, row.State, row.PreviewState, row.Count,
            new DateTimeOffset(DateTime.SpecifyKind(row.Created, DateTimeKind.Utc)))).ToArray();
    }

    public async Task<IReadOnlyList<PublishedSupplementChange>> ListPublishedSupplementChangesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];
        var scopes = ProjectReleaseChangeOverview.Categories.Keys.Select(scope => scope.ToString()).ToArray();
        var result = new List<PublishedSupplementChange>();
        await using var connection = await OpenAsync(ct);
        foreach (var ids in projectIds.Distinct().Chunk(500))
        {
            var rows = await connection.QueryAsync<(Guid Id, Guid ProjectId, string Scope, string? Reason, string? Selections)>(new CommandDefinition(
                """
                SELECT r.id, r.project_id, r.release_scope, r.change_reason, r.change_reason_selections_json
                FROM release_package r JOIN project p ON p.id=r.project_id
                WHERE r.project_id IN @Ids AND (@CompanyId IS NULL OR p.organization_id=@CompanyId)
                  AND r.state=@Published AND r.release_scope IN @Scopes
                ORDER BY r.created_at DESC
                """, new { Ids = ids, CompanyId = TenantContext.CompanyId, Published = nameof(ReleasePackageState.Published), Scopes = scopes },
                cancellationToken: ct));
            var byProject = rows.ToLookup(row => row.ProjectId);
            foreach (var id in ids)
                result.AddRange(byProject[id].Select(row => new PublishedSupplementChange(row.Id, Enum.Parse<ReleaseScope>(row.Scope),
                    row.Reason, ReadChangeReasonSelections(row.Selections))));
        }
        return result;
    }

    private static IReadOnlyList<ReleaseChangeReasonSelection> ReadChangeReasonSelections(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [] : JsonSerializer.Deserialize<List<ReleaseChangeReasonSelection>>(value, JsonSerializerOptions.Web) ?? [];

    public async Task<IReadOnlyList<ReleasePackage>> ListProductionDrawingPackagesAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        // Keep long-lead credits and the legacy mechanical BOM fallback in the quantity baseline.
        var rows = (await connection.QueryAsync<ReleasePackageRow>(new CommandDefinition(
            """
            SELECT id,project_id,package_number,state,release_scope,whole_set_multiplier,release_set_selection_json,created_at,published_at,
                   reference_snapshot_id, (SELECT scope_snapshot.root_document_id FROM reference_snapshot scope_snapshot
                     WHERE scope_snapshot.id=release_package.reference_snapshot_id
                       AND JSON_TYPE(JSON_EXTRACT(scope_snapshot.root_json, '$.documentId'))='STRING') AS ScopeRootDocumentId,
                   non_standard_bom_version_id,non_standard_bom_snapshot_json,
                   CASE WHEN non_standard_bom_version_id IS NULL AND JSON_LENGTH(non_standard_bom_snapshot_json)=0
                        THEN mechanical_bom_snapshot_json ELSE '[]' END AS mechanical_bom_snapshot_json,
                   version_bindings_json,selected_bom_item_ids_json,confirmed_removed_bom_item_ids_json,pdf_title_block_snapshot_json,pdf_delivery_artifacts_json,model_delivery_artifacts_json,
                   drawing_priority,drawing_required_on,drawing_delivery_overrides_json
            FROM release_package
            WHERE project_id=@ProjectId AND state='Published'
              AND release_scope IN ('NonStandardWithDrawing','NonStandardSupplement','NonStandardLongLead','LegacyCombined')
            """, new { ProjectId = projectId }, cancellationToken: cancellationToken))).AsList();
        if (rows.Count == 0) return [];
        var approvals = (await connection.QueryAsync<ApprovalTaskRow>(new CommandDefinition(
            """
            SELECT id,release_package_id,stage,step_order,step_name,assignee,decision_by,decision_value,decision_comment,decided_at
            FROM approval_task WHERE release_package_id IN @PackageIds AND decision_value='Approved' ORDER BY step_order
            """, new { PackageIds = rows.Select(row => row.Id).ToArray() }, cancellationToken: cancellationToken)))
            .ToLookup(task => task.ReleasePackageId);
        // Sort references in memory so MySQL never has to sort the large frozen BOM payloads.
        return rows.OrderByDescending(row => row.CreatedAt).Select(row => MapReleasePackage(row, approvals[row.Id])).ToArray();
    }

    // 列表与单包必须读取同一份冻结配置，避免送审、退回或发布时丢失按套抵扣信息。
    private const string ReleasePackageSelect =
        """
        SELECT id, project_id, package_number, state, release_scope, workflow_code, workflow_version, emergency_roles_json, selected_bom_item_ids_json, confirmed_removed_bom_item_ids_json, related_opl_issue_ids_json, drawing_document_count, electrical_drawing_files_json, version_bindings_json, creates_manufacturing_baseline, locks_documents, whole_set_multiplier, drawing_review_json, pdf_title_block_snapshot_json, pdf_delivery_artifacts_json, model_delivery_artifacts_json,
               reference_snapshot_id, (SELECT scope_snapshot.root_document_id FROM reference_snapshot scope_snapshot WHERE scope_snapshot.id=release_package.reference_snapshot_id AND JSON_TYPE(JSON_EXTRACT(scope_snapshot.root_json, '$.documentId'))='STRING') AS ScopeRootDocumentId, mechanical_bom_revision, electrical_bom_revision, mechanical_bom_snapshot_json, electrical_bom_snapshot_json,
               standard_bom_version_id, non_standard_bom_version_id, electrical_bom_version_id, standard_bom_revision, non_standard_bom_revision,
               standard_bom_snapshot_json, non_standard_bom_snapshot_json, change_number, change_reason, change_reason_selections_json,
               formal_supplement_policy_snapshotted, formal_supplement_maximum_count, formal_supplement_valid_days, effective_serial_from, effective_serial_to,
               drawing_priority, drawing_required_on, drawing_delivery_overrides_json, bom_item_delivery_overrides_json, release_set_selection_json,
               published_at, published_path, publish_error, preview_state, preview_error, preview_attempts, preview_updated_at, created_at, row_version, enables_historical_bom_sync
        FROM release_package
        """;

    public async Task<IReadOnlyList<ReleasePackage>> ListPublishedProcurementPackagesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];
        // 只读备料需求依赖的冻结版本、选行和套数。无需逐包加载审批链和图纸交付文件。
        await using var connection = await OpenAsync(ct);
        var result = new List<ReleasePackage>();
        foreach (var ids in projectIds.Distinct().Chunk(500))
        {
            var rows = await connection.QueryAsync<ReleasePackageRow>(new CommandDefinition("""
                SELECT r.id,r.project_id,r.package_number,r.state,r.release_scope,r.created_at,r.published_at,
                       r.whole_set_multiplier,r.release_set_selection_json,r.selected_bom_item_ids_json,
                       r.confirmed_removed_bom_item_ids_json,r.standard_bom_snapshot_json,
                       r.standard_bom_version_id,r.non_standard_bom_version_id,r.electrical_bom_version_id,
                       r.mechanical_bom_snapshot_json,
                       r.non_standard_bom_snapshot_json,r.electrical_bom_snapshot_json
                FROM release_package r JOIN project p ON p.id=r.project_id
                WHERE r.project_id IN @ids AND (@company IS NULL OR p.organization_id=@company)
                  AND r.state='Published' AND r.published_at IS NOT NULL
                """, new { ids, company = TenantContext.CompanyId }, cancellationToken: ct));
            // 发布包内可能有数万行冻结 BOM，避免让 MySQL 在排序缓冲区中搬运大 JSON。
            result.AddRange(rows.OrderByDescending(row => row.CreatedAt).Select(row => MapReleasePackage(row, [])));
        }
        return result;
    }

    public async Task<IReadOnlyList<ReleasePackage>> ListReleasePackagesAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<ReleasePackageRow>(new CommandDefinition(
            ReleasePackageSelect + " WHERE project_id = @ProjectId",
            new { ProjectId = projectId },
            cancellationToken: cancellationToken));
        var result = new List<ReleasePackage>();
        foreach (var row in rows.OrderByDescending(row => row.CreatedAt))
        {
            result.Add(await MapReleasePackageAsync(connection, null, row, cancellationToken));
        }

        return result;
    }

    public async Task<IReadOnlyList<PendingApprovalTask>> ListPendingApprovalTasksAsync(Guid projectId, CancellationToken cancellationToken)
        => (await ListPendingApprovalTasksByProjectAsync([projectId], cancellationToken))[projectId].ToArray();

    public async Task<IReadOnlyDictionary<string, string>> ApprovalDisplayNamesAsync(string[] accounts, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<(string Account, string Name)>(new CommandDefinition(
            "SELECT username, display_name FROM pdm_user WHERE username IN @Accounts",
            new { Accounts = accounts }, cancellationToken: ct));
        return rows.ToDictionary(x => x.Account, x => x.Name, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyDictionary<string, string>> ApprovalSubmittersAsync(string[] recordIds, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<(string RecordId, string Actor)>(new CommandDefinition(
            """
            SELECT entity_id,actor FROM audit_entry
            WHERE entity_id IN @RecordIds AND action_name IN ('program-template.submit','release-package.submit','release-package.resubmit')
            ORDER BY occurred_at DESC
            """, new { RecordIds = recordIds }, cancellationToken: ct));
        return rows.GroupBy(x => x.RecordId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Actor, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<ILookup<Guid, PendingApprovalTask>> ListPendingApprovalTasksByProjectAsync(
        IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (projectIds.Count == 0) return Array.Empty<PendingApprovalTask>().ToLookup(_ => Guid.Empty);
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<PendingApprovalTaskRow>(new CommandDefinition(
            """
            SELECT package.project_id, task.id, task.release_package_id, package.package_number, task.stage,
                   package.state package_state, package.release_scope, task.assignee, task.participants_json, package.created_at,
                   (SELECT first_step.decision_by FROM approval_task first_step
                    WHERE first_step.release_package_id=package.id AND first_step.decision_value='Approved'
                      AND first_step.decision_comment='提交人自检'
                    ORDER BY first_step.step_order LIMIT 1) submitted_by
            FROM release_package package
            INNER JOIN project p ON p.id=package.project_id
            INNER JOIN approval_task task ON task.release_package_id=package.id
            WHERE package.project_id IN @ProjectIds
              AND (@CompanyId IS NULL OR p.organization_id=@CompanyId)
              AND package.state IN ('ProcessReview','Approval')
              AND task.decision_value IS NULL
              AND NOT EXISTS (
                  SELECT 1 FROM approval_task earlier
                  WHERE earlier.release_package_id=task.release_package_id
                    AND earlier.decision_value IS NULL
                    AND earlier.step_order < task.step_order)
            ORDER BY package.created_at
            """,
            new { ProjectIds = projectIds.Distinct().ToArray(), CompanyId = TenantContext.CompanyId }, cancellationToken: cancellationToken));
        return rows.ToLookup(row => row.ProjectId, row =>
        {
            var group = ApprovalGroupJson.Read(row.ParticipantsJson);
            return new PendingApprovalTask(row.Id, row.ReleasePackageId, row.PackageNumber, Enum.Parse<ApprovalStage>(row.Stage),
                Enum.Parse<ReleasePackageState>(row.PackageState), row.Assignee, AsUtc(row.CreatedAt))
                { SubmittedBy = row.SubmittedBy ?? group?.ElectricalApproval?.Submitter, Participants = group, ElectricalApproval = group?.ElectricalApproval is not null, Scope = Enum.Parse<ReleaseScope>(row.ReleaseScope) };
        });
    }

    public async Task<ReleasePackage?> FindReleasePackageAsync(Guid releasePackageId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await FindReleasePackageAsync(connection, null, releasePackageId, cancellationToken);
    }

    public async Task<UserAccount?> FindUserAsync(string username, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<UserRow>(new CommandDefinition(
            "SELECT id,username,display_name,password_hash,role,assigned_role_code RoleCode,company_id CompanyId,cross_company_view CrossCompanyView,is_active,token_version,initial_password_change_required InitialPasswordChangeRequired,next_login_password_change_required NextLoginPasswordChangeRequired FROM pdm_user WHERE username=@Username LIMIT 1",
            new { Username = username },
            cancellationToken: cancellationToken));
        if (row is null) return null;
        var roleCodes = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT role_code FROM pdm_user_role WHERE user_id=@UserId ORDER BY is_primary DESC,created_at,role_code",
            new { UserId = row.Id }, cancellationToken: cancellationToken))).ToArray();
        return new UserAccount(row.Id, row.Username, row.DisplayName, row.PasswordHash, Enum.Parse<UserRole>(row.Role), row.IsActive, row.TokenVersion, row.RoleCode, row.CompanyId, row.CrossCompanyView, roleCodes, row.InitialPasswordChangeRequired)
        { NextLoginPasswordChangeRequired = row.NextLoginPasswordChangeRequired };
    }

    public async Task<UserProfile?> FindUserProfileAsync(string username, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<UserProfileRow>(new CommandDefinition(
            "SELECT username,display_name DisplayName,nickname,gender,landline,mobile_phone MobilePhone,email,theme FROM pdm_user WHERE username=@Username LIMIT 1",
            new { Username = username }, cancellationToken: cancellationToken));
        return row is null ? null : MapUserProfile(row);
    }

    public async Task<UserProfile> UpdateUserProfileAsync(string username, string? nickname, string gender, string? landline, string? mobilePhone, string? email, string? theme, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE pdm_user SET nickname=@Nickname,gender=@Gender,landline=@Landline,mobile_phone=@MobilePhone,email=@Email,theme=COALESCE(@Theme,theme),row_version=row_version+1 WHERE username=@Username",
            new { Username = username, Nickname = nickname, Gender = gender, Landline = landline, MobilePhone = mobilePhone, Email = email, Theme = theme }, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmNotFoundException("用户不存在。");
        return await FindUserProfileAsync(username, cancellationToken) ?? throw new PdmNotFoundException("用户不存在。");
    }

    public async Task<UserAccount> UpdateUserPasswordAsync(UserAccount account, string passwordHash, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE pdm_user SET password_hash=@PasswordHash,next_login_password_change_required=0,
                token_version=token_version+1,row_version=row_version+1
            WHERE id=@Id AND is_active=1 AND token_version=@TokenVersion
            """, new { account.Id, account.TokenVersion, PasswordHash = passwordHash }, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("账号状态已变化，请重新登录后修改密码。");
        return account with { PasswordHash = passwordHash, NextLoginPasswordChangeRequired = false, TokenVersion = account.TokenVersion + 1 };
    }

    public async Task<bool> CompleteInitialPasswordChangeAsync(Guid userId, long expectedTokenVersion, string passwordHash, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE pdm_user SET password_hash=@PasswordHash,initial_password_change_required=0,next_login_password_change_required=0,
                token_version=token_version+1,row_version=row_version+1
            WHERE id=@UserId AND is_active=1 AND token_version=@ExpectedTokenVersion
                AND (initial_password_change_required=1 OR next_login_password_change_required=1)
            """, new { UserId = userId, ExpectedTokenVersion = expectedTokenVersion, PasswordHash = passwordHash }, cancellationToken: cancellationToken));
        return affected == 1;
    }

    public async Task<UserAccount> ResetManagedPasswordAsync(string username, string passwordHash, ManagedUserEditActor actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var (settings, accounts) = await ReadUserAdministrationStateAsync(connection, transaction, cancellationToken);
        new ManagedAccountAccess(settings, accounts, actor.Username, actor.CompanyId)
            .RequirePasswordReset(ManagedAccountAccess.FindTarget(accounts, username));
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE pdm_user SET password_hash=@PasswordHash,token_version=token_version+1,row_version=row_version+1 WHERE username=@Username",
            new { Username = username, PasswordHash = passwordHash }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmNotFoundException("用户不存在。");
        await transaction.CommitAsync(cancellationToken);
        return await FindUserAsync(username, cancellationToken) ?? throw new PdmNotFoundException("用户不存在。");
    }

    public async Task CreatePasswordResetRequestAsync(UserAccount user, DateTimeOffset requestedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO password_reset_request(id,user_id,requester_username,requester_display_name,active_username,requested_at)
            VALUES(@Id,@UserId,@Username,@DisplayName,@Username,@RequestedAt)
            ON DUPLICATE KEY UPDATE requester_display_name=VALUES(requester_display_name),requested_at=VALUES(requested_at)
            """,
            new { Id = Guid.NewGuid(), UserId = user.Id, user.Username, user.DisplayName, RequestedAt = requestedAt.UtcDateTime }, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<PasswordResetTask>> ListPasswordResetTasksAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<PasswordResetTaskRow>(new CommandDefinition(
            "SELECT id,requester_username Username,requester_display_name DisplayName,requested_at RequestedAt FROM password_reset_request WHERE completed_at IS NULL ORDER BY requested_at",
            cancellationToken: cancellationToken));
        return rows.Select(row => new PasswordResetTask(row.Id, row.Username, row.DisplayName, new DateTimeOffset(DateTime.SpecifyKind(row.RequestedAt, DateTimeKind.Utc)))).ToArray();
    }

    public async Task CompletePasswordResetTaskAsync(Guid taskId, string passwordHash, string actor, DateTimeOffset completedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var username = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT requester_username FROM password_reset_request WHERE id=@TaskId AND completed_at IS NULL FOR UPDATE",
            new { TaskId = taskId }, transaction, cancellationToken: cancellationToken));
        if (string.IsNullOrWhiteSpace(username)) throw new PdmNotFoundException("密码重置申请不存在或已处理。");
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE pdm_user SET password_hash=@PasswordHash,token_version=token_version+1,row_version=row_version+1 WHERE username=@Username",
            new { Username = username, PasswordHash = passwordHash }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE password_reset_request SET active_username=NULL,completed_at=@CompletedAt,completed_by=@Actor WHERE id=@TaskId",
            new { TaskId = taskId, CompletedAt = completedAt.UtcDateTime, Actor = actor }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<int> CountUsersAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM pdm_user", cancellationToken: cancellationToken));
    }

    private static UserProfile MapUserProfile(UserProfileRow row) => new(row.Username, row.DisplayName, row.Nickname, row.Gender, row.Landline, row.MobilePhone, row.Email, string.IsNullOrWhiteSpace(row.Theme) ? "g" : row.Theme);

    private sealed class UserProfileRow
    {
        public string Username { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string? Nickname { get; init; }
        public string Gender { get; init; } = "unspecified";
        public string? Landline { get; init; }
        public string? MobilePhone { get; init; }
        public string? Email { get; init; }
        public string? Theme { get; init; }
    }

    private sealed class PasswordResetTaskRow
    {
        public Guid Id { get; init; }
        public string Username { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public DateTime RequestedAt { get; init; }
    }

    public async Task<IReadOnlyList<AuditEntry>> ListAuditAsync(string actor, UserRole role, int take, CancellationToken cancellationToken)
    {
        var canViewAll = await HasUserPermissionAsync(actor, role, PermissionCodes.AuditView, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var limit = Math.Clamp(take, 1, 500);
        var rows = await connection.QueryAsync<AuditRow>(new CommandDefinition(
            canViewAll
                ? "SELECT id,occurred_at,actor,action_name,entity_type,entity_id,detail_json FROM audit_entry ORDER BY occurred_at DESC LIMIT @Limit"
                : "SELECT id,occurred_at,actor,action_name,entity_type,entity_id,detail_json FROM audit_entry WHERE actor=@Actor ORDER BY occurred_at DESC LIMIT @Limit",
            new { Actor = actor, Limit = limit }, cancellationToken: cancellationToken));
        return rows.Select(row => new AuditEntry(row.Id, DateTime.SpecifyKind(row.OccurredAt, DateTimeKind.Utc), row.Actor, row.ActionName, row.EntityType, row.EntityId, ReadAuditDetail(row.DetailJson))).ToArray();
    }

    public async Task<IReadOnlyList<AuditEntry>> ListStandardStructureReferenceAuditsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<AuditRow>(new CommandDefinition(
            "SELECT id,occurred_at,actor,action_name,entity_type,entity_id,detail_json FROM audit_entry WHERE action_name='standard-structure.reference' AND entity_type='StandardStructure' ORDER BY occurred_at DESC",
            cancellationToken: cancellationToken));
        return rows.Select(row => new AuditEntry(row.Id, DateTime.SpecifyKind(row.OccurredAt, DateTimeKind.Utc), row.Actor, row.ActionName, row.EntityType, row.EntityId, ReadAuditDetail(row.DetailJson))).ToArray();
    }

    public Task<IReadOnlyList<AuditEntry>> ListProjectAuditAsync(Guid projectId, int take, CancellationToken cancellationToken) =>
        ReadProjectAuditAsync(projectId, take, includePlanRecords: false, cancellationToken);

    public Task<IReadOnlyList<AuditEntry>> ListProjectRecordAuditAsync(Guid projectId, int take, CancellationToken ct) =>
        ReadProjectAuditAsync(projectId, take, includePlanRecords: true, ct);

    public async Task<bool> MatchesProjectManagerNoteAsync(Guid noteId, Guid projectId, string actor, string content, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS(SELECT 1 FROM audit_entry WHERE id=@NoteId AND action_name='project.manager-note'
                AND entity_type='Project' AND entity_id=@ProjectId
                AND CAST(LOWER(actor) AS BINARY)=CAST(LOWER(@Actor) AS BINARY)
                AND CAST(JSON_UNQUOTE(JSON_EXTRACT(detail_json,'$.detail')) AS BINARY)=CAST(@Content AS BINARY))
            """, new { NoteId = noteId, ProjectId = projectId.ToString(), Actor = actor, Content = content }, cancellationToken: ct));
    }

    private async Task<IReadOnlyList<AuditEntry>> ReadProjectAuditAsync(Guid projectId, int take, bool includePlanRecords, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var limit = Math.Clamp(take, 1, 500);
        var projectIdText = projectId.ToString();
        var sql = includePlanRecords ? ProjectRecordAuditReadSql() : ProjectAuditReadSql();
        var rows = await connection.QueryAsync<AuditRow>(new CommandDefinition(sql,
            new { ProjectId = projectId, ProjectIdText = projectIdText, Limit = limit }, cancellationToken: ct));
        return rows.Select(MapAudit).ToArray();
    }

    public async Task<IReadOnlyList<AuditEntry>> ListProjectOverviewRecordsAsync(IReadOnlyList<Guid> projectIds, int take, CancellationToken ct)
    {
        var ids = projectIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var texts = ids.Select(id => id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parameters = new DynamicParameters(new { Limit = Math.Clamp(take, 1, 500) });
        var sql = ids.Select((id, index) => {
            var prefix = $"p{index}";
            parameters.Add($"{prefix}ProjectId", id);
            parameters.Add($"{prefix}ProjectIdText", id.ToString());
            return ProjectAuditReadSql(prefix);
        });
        await using var connection = await OpenAsync(ct);
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(string.Join(";\n", sql), parameters, cancellationToken: ct));
        var records = new List<AuditEntry>();
        foreach (var id in ids)
            records.AddRange((await results.ReadAsync<AuditRow>()).Where(row => texts.Contains(row.EntityId)
                && row.ActionName is "project.manager-note" or "project.todo.create").Select(MapAudit));
        return records.DistinctBy(entry => entry.Id).OrderByDescending(entry => entry.OccurredAt).ToArray();
    }

    private static AuditEntry MapAudit(AuditRow row)
    {
        using var document = JsonDocument.Parse(row.DetailJson);
        var payload = document.RootElement;
        return new(row.Id, DateTime.SpecifyKind(row.OccurredAt, DateTimeKind.Utc), row.Actor, row.ActionName, row.EntityType, row.EntityId, ReadAuditDetail(payload, row.DetailJson))
        {
            RelatedProjectNoteId = payload.TryGetProperty("relatedProjectNoteId", out var relatedNoteId)
                && relatedNoteId.ValueKind == JsonValueKind.String && relatedNoteId.TryGetGuid(out var noteId) ? noteId : null
        };
    }

    // Keep the same per-project recent window before selecting overview records.
    private static string ProjectAuditReadSql(string prefix = "") => $$"""
            SELECT audit.id,audit.occurred_at,audit.actor,audit.action_name,audit.entity_type,audit.entity_id,audit.detail_json
            FROM audit_entry audit
            INNER JOIN (
                SELECT candidate.id,candidate.occurred_at
                FROM (
                    SELECT 'Project' entity_type,@{{prefix}}ProjectIdText entity_id
                    UNION SELECT 'BomItem',@{{prefix}}ProjectIdText
                    UNION SELECT 'PdmDocument',BIN_TO_UUID(id) FROM document WHERE project_id=@{{prefix}}ProjectId
                    UNION SELECT 'DocumentVersion',BIN_TO_UUID(id) FROM document WHERE project_id=@{{prefix}}ProjectId
                    UNION SELECT 'DocumentVersion',BIN_TO_UUID(version.id) FROM document_version version
                        JOIN document ON document.id=version.document_id WHERE document.project_id=@{{prefix}}ProjectId
                    UNION SELECT 'ReleasePackage',BIN_TO_UUID(id) FROM release_package WHERE project_id=@{{prefix}}ProjectId
                    UNION SELECT 'ApprovalTask',BIN_TO_UUID(task.id) FROM approval_task task
                        JOIN release_package package ON package.id=task.release_package_id WHERE package.project_id=@{{prefix}}ProjectId
                ) target JOIN LATERAL (
                    SELECT entry.id,entry.occurred_at FROM audit_entry entry FORCE INDEX (ix_audit_entity_recent)
                    WHERE entry.entity_type=target.entity_type AND entry.entity_id=target.entity_id
                    ORDER BY entry.occurred_at DESC,entry.id DESC LIMIT @Limit
                ) candidate ON TRUE
                ORDER BY candidate.occurred_at DESC,candidate.id DESC
                LIMIT @Limit
            ) recent ON recent.id=audit.id
            ORDER BY audit.occurred_at DESC,audit.id DESC
            """;

    // Read the bounded regular and planning windows independently to preserve the regular index path.
    // Legacy progress records require the saved task and the server-written project code to match.
    private static string ProjectRecordAuditReadSql() => $$"""
            WITH scoped_plan AS (
                SELECT plan.id,plan.payload_json,p.code FROM project_plan plan
                JOIN project p ON p.id=plan.project_id WHERE plan.project_id=@ProjectId
            ), plan_targets AS (
                SELECT 'ProjectPlan' entity_type,BIN_TO_UUID(id) entity_id,code FROM scoped_plan
                UNION SELECT 'ProjectPlanTask',task.id,plan.code FROM scoped_plan plan
                    JOIN JSON_TABLE(IF(JSON_VALID(plan.payload_json),plan.payload_json,'{}'), '$.tasks[*]'
                        COLUMNS(id VARCHAR(36) PATH '$.id')) task ON TRUE WHERE task.id IS NOT NULL
                UNION SELECT 'ProjectPlanTask',task.id,plan.code FROM scoped_plan plan
                    JOIN JSON_TABLE(IF(JSON_VALID(plan.payload_json),plan.payload_json,'{}'), '$.changeDraftSource.tasks[*]'
                        COLUMNS(id VARCHAR(36) PATH '$.id')) task ON TRUE WHERE task.id IS NOT NULL
                UNION SELECT 'ProjectPlanTask',task.id,plan.code FROM scoped_plan plan
                    JOIN project_plan_version version ON version.plan_id=plan.id
                    JOIN JSON_TABLE(IF(JSON_VALID(version.snapshot_json),version.snapshot_json,'{}'), '$.tasks[*]'
                        COLUMNS(id VARCHAR(36) PATH '$.id')) task ON TRUE WHERE task.id IS NOT NULL
            ), planning_records AS (
                SELECT recent.* FROM plan_targets target JOIN LATERAL (
                    SELECT entry.id,entry.occurred_at,entry.actor,entry.action_name,entry.entity_type,entry.entity_id,entry.detail_json
                    FROM audit_entry entry FORCE INDEX (ix_audit_entity_recent)
                    WHERE entry.entity_type=target.entity_type AND entry.entity_id=target.entity_id
                    AND CASE WHEN JSON_CONTAINS_PATH(entry.detail_json,'one','$.projectId')
                        THEN JSON_UNQUOTE(JSON_EXTRACT(entry.detail_json,'$.projectId'))=@ProjectIdText
                        ELSE target.entity_type='ProjectPlan' OR LOCATE(CAST(CONCAT(target.code,'；') AS BINARY),
                            CAST(JSON_UNQUOTE(JSON_EXTRACT(entry.detail_json,'$.detail')) AS BINARY))=1 END
                    AND CASE WHEN target.entity_type='ProjectPlan' THEN entry.action_name='project-plan.bom-release'
                        ELSE entry.action_name='project-plan.progress'
                            AND RIGHT(JSON_UNQUOTE(JSON_EXTRACT(entry.detail_json,'$.detail')),5)='；100%' END
                    ORDER BY entry.occurred_at DESC,entry.id DESC LIMIT @Limit
                ) recent ON TRUE
                ORDER BY recent.occurred_at DESC,recent.id DESC LIMIT @Limit
            ), regular_records AS (
                {{ProjectAuditReadSql()}}
            )
            SELECT * FROM regular_records
            UNION ALL SELECT * FROM planning_records
            ORDER BY occurred_at DESC,id DESC LIMIT @Limit
            """;

    private static string ReadAuditDetail(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ReadAuditDetail(document.RootElement, json);
    }

    private static string ReadAuditDetail(JsonElement payload, string json) =>
        payload.TryGetProperty("detail", out var detail) ? detail.GetString() ?? string.Empty : json;

    private async Task<MySqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<Project?> FindProjectAsync(DbConnection connection, DbTransaction? transaction, Guid projectId, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<ProjectRow>(new CommandDefinition(
            """
            SELECT p.id,p.code,p.name,p.project_alias,p.organization_id,o.name organization_name,p.project_type_code,
                   p.equipment_type_code,p.customer_code,p.customer_name,p.customer_project_sequence,p.device_model,
                   p.signed_date,p.is_special_initiation,p.source_application_id,p.source_application_number,p.delivery_date,p.historical_updated_date,p.historical_remarks,p.quantity,p.parent_project_id,p.root_project_id,p.child_sequence,p.bom_item_category_code,
                   p.owner,p.vault_location,p.release_location,p.is_active,p.created_at,
                   COALESCE(p.execution_unit_id,root.execution_unit_id) execution_unit_id,execution_unit.name execution_unit_name
            FROM project p LEFT JOIN project_organization o ON o.id=p.organization_id
            LEFT JOIN project root ON root.id=COALESCE(p.root_project_id,p.id)
            LEFT JOIN organization_unit execution_unit ON execution_unit.id=COALESCE(p.execution_unit_id,root.execution_unit_id)
            WHERE p.id=@ProjectId
            """,
            new { ProjectId = projectId },
            transaction,
            cancellationToken: cancellationToken));
        if (row is null) return null;
        var serials = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT serial_number FROM project_serial_number WHERE project_id=@ProjectId ORDER BY sequence_no",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        var responsibleUsers = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT username FROM project_responsible WHERE project_id=@ProjectId ORDER BY username",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        var responsibles = responsibleUsers.ToArray();
        if (responsibles.Length == 0 && !string.IsNullOrWhiteSpace(row.Owner)) responsibles = [row.Owner];
        var assignments = (await connection.QueryAsync<ProjectAssignmentRow>(new CommandDefinition(
            "SELECT project_id,username,assignment_type FROM project_assignment WHERE project_id IN @ProjectIds ORDER BY username",
            new { ProjectIds = new[] { row.RootProjectId ?? row.Id, row.Id }.Distinct().ToArray() }, transaction, cancellationToken: cancellationToken))).ToArray();
        return MapProject(row, serials.ToArray(), responsibles, assignments);
    }

    private static async Task<PdmDocument?> FindDocumentAsync(DbConnection connection, DbTransaction? transaction, Guid documentId, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<DocumentRow>(new CommandDefinition(
            """
            SELECT id,project_id,folder_id,drawing_number,name,file_name,kind,lifecycle_state,revision_label,
                   checked_out_by,checked_out_at,checkout_session_id,checkout_machine,checkout_last_heartbeat_at,
                   checkout_lease_expires_at,checkout_release_requested_by,checkout_release_requested_at,
                   checkout_release_request_reason,row_version,updated_at,deleted_at,deleted_by,delete_reason,purged_at,
                   (SELECT COUNT(*) FROM document_version v WHERE v.document_id=document.id) stored_version_count,
                   (SELECT MAX(v.drawing_version_number) FROM document_version v WHERE v.document_id=document.id) drawing_version_number,
                   (SELECT v.revision_label FROM document_version v JOIN release_package p ON p.id=v.release_package_id
                    WHERE v.document_id=document.id AND v.version_status='Released' AND p.state='Published'
                    ORDER BY v.revision_label DESC LIMIT 1) published_version
            FROM document WHERE id = @DocumentId AND deleted_at IS NULL AND purged_at IS NULL
            """,
            new { DocumentId = documentId },
            transaction,
            cancellationToken: cancellationToken));
        return row is null ? null : MapDocument(row);
    }

    private async Task<ReleasePackage?> FindReleasePackageAsync(DbConnection connection, DbTransaction? transaction, Guid packageId, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<ReleasePackageRow>(new CommandDefinition(
            ReleasePackageSelect + " WHERE id = @PackageId",
            new { PackageId = packageId },
            transaction,
            cancellationToken: cancellationToken));
        return row is null ? null : await MapReleasePackageAsync(connection, transaction, row, cancellationToken);
    }

    private static Project MapProject(ProjectRow row, IReadOnlyList<string>? serialNumbers = null, IReadOnlyList<string>? responsibleUsers = null,
        IReadOnlyList<ProjectAssignmentRow>? assignments = null, ProjectActivityRow? activity = null)
    {
        var directManager = FindSingleAssignment(assignments, row.Id, ProjectAssignmentType.PrimaryProjectManager);
        var directStaffing = row.ParentProjectId is null ? null : ReadDirectChildStaffing(assignments, row.Id, directManager);
        return new(row.Id, row.Code, row.Name, row.Owner, row.VaultLocation, row.ReleaseLocation, row.IsActive)
        {
            ProjectAlias = row.ProjectAlias,
            OrganizationId = row.OrganizationId,
            OrganizationName = row.OrganizationName,
            ProjectTypeCode = row.ProjectTypeCode,
            EquipmentTypeCode = row.EquipmentTypeCode,
            CustomerCode = row.CustomerCode,
            CustomerName = row.CustomerName,
            CustomerProjectSequence = row.CustomerProjectSequence,
            DeviceModel = row.DeviceModel,
            SignedDate = row.SignedDate is null ? null : DateOnly.FromDateTime(row.SignedDate.Value),
            IsSpecialInitiation = row.IsSpecialInitiation, SourceApplicationId = row.SourceApplicationId, SourceApplicationNumber = row.SourceApplicationNumber,
            DeliveryDate = row.DeliveryDate is null ? null : DateOnly.FromDateTime(row.DeliveryDate.Value),
            HistoricalUpdatedDate = row.HistoricalUpdatedDate is DateTime historicalDate ? DateOnly.FromDateTime(historicalDate) : null,
            HistoricalRemarks = row.HistoricalRemarks,
            CreatedAt = row.CreatedAt is DateTime created ? new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc)) : null,
            Quantity = row.Quantity,
            ParentProjectId = row.ParentProjectId,
            RootProjectId = row.RootProjectId ?? row.Id,
            ChildSequence = row.ChildSequence,
            BomItemCategoryCode = row.BomItemCategoryCode,
            SerialNumbers = serialNumbers ?? [],
            ResponsibleUsers = responsibleUsers ?? (string.IsNullOrWhiteSpace(row.Owner) ? [] : [row.Owner]),
            ExecutionUnitId = row.ExecutionUnitId,
            ExecutionUnitName = row.ExecutionUnitName,
            PrimaryProjectManager = row.ParentProjectId is null
                ? directManager
                : directManager ?? FindSingleAssignment(assignments, row.RootProjectId ?? row.Id, ProjectAssignmentType.PrimaryProjectManager),
            CollaborativeProjectManagers = FindAssignments(assignments, row.RootProjectId ?? row.Id, ProjectAssignmentType.CollaborativeProjectManager),
            DesignLead = FindSingleAssignment(assignments, row.RootProjectId ?? row.Id, ProjectAssignmentType.DesignLead),
            DesignLeads = FindAssignments(assignments, row.RootProjectId ?? row.Id, ProjectAssignmentType.DesignLead),
            DirectStaffing = directStaffing,
            Designers = FindAssignments(assignments, row.Id, ProjectAssignmentType.Designer),
            PhaseOwners = FindPhaseOwners(assignments, row.Id),
            CustomPositionMembers = assignments?.Where(item => item.ProjectId == row.Id && item.AssignmentType.StartsWith("Post:", StringComparison.Ordinal))
                .GroupBy(item => item.AssignmentType[5..]).ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(item => item.Username).ToArray()) ?? new Dictionary<string, IReadOnlyList<string>>(),
            DocumentCount = activity?.DocumentCount,
            ModelDocumentCount = activity?.ModelDocumentCount,
            DrawingDocumentCount = activity?.DrawingDocumentCount,
            BusinessStatus = activity is null ? null : BuildBusinessStatus(activity),
            HasReleaseAttention = activity?.HasReleaseAttention ?? false,
            LatestPublishedAt = activity?.LatestPublishedAt is DateTime published ? new DateTimeOffset(DateTime.SpecifyKind(published, DateTimeKind.Utc)) : null,
            LatestPurchasedBomPublishedAt = activity?.LatestPurchasedBomPublishedAt is DateTime purchased ? new DateTimeOffset(DateTime.SpecifyKind(purchased, DateTimeKind.Utc)) : null,
            HasUnreceivedNonStandardRelease = activity?.HasUnreceivedNonStandardRelease ?? false,
            RootDocumentCheckedOutBy = activity?.RootDocumentCheckedOutBy
        };
    }

    private static DirectProjectStaffing ReadDirectChildStaffing(IReadOnlyList<ProjectAssignmentRow>? assignments,
        Guid projectId, string? manager)
    {
        List<string>? collaborators = null;
        List<string>? leads = null;
        foreach (var assignment in assignments ?? [])
        {
            if (assignment.ProjectId != projectId) continue;
            if (assignment.AssignmentType == nameof(ProjectAssignmentType.CollaborativeProjectManager))
                (collaborators ??= []).Add(assignment.Username);
            else if (assignment.AssignmentType == nameof(ProjectAssignmentType.DesignLead))
                (leads ??= []).Add(assignment.Username);
        }
        return new(manager, collaborators ?? [], leads ?? []);
    }

    private async Task<IReadOnlyList<Project>> MapProjectsAsync(DbConnection connection, DbTransaction? transaction, IEnumerable<ProjectRow> rows, CancellationToken cancellationToken, bool includeStatistics = true, bool fullList = false)
    {
        var rowArray = rows.ToArray();
        if (rowArray.Length == 0) return [];
        var serialRows = await connection.QueryAsync<ProjectSerialRow>(new CommandDefinition(
            "SELECT project_id,sequence_no,serial_number FROM project_serial_number WHERE project_id IN @ProjectIds ORDER BY project_id,sequence_no",
            new { ProjectIds = rowArray.Select(row => row.Id).ToArray() }, transaction, cancellationToken: cancellationToken));
        var serials = serialRows.GroupBy(row => row.ProjectId).ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(row => row.SerialNumber).ToArray());
        var responsibleRows = await connection.QueryAsync<ProjectResponsibleRow>(new CommandDefinition(
            "SELECT project_id,username FROM project_responsible WHERE project_id IN @ProjectIds ORDER BY project_id,username",
            new { ProjectIds = rowArray.Select(row => row.Id).ToArray() }, transaction, cancellationToken: cancellationToken));
        var responsibles = responsibleRows.GroupBy(row => row.ProjectId).ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(row => row.Username).ToArray());
        var rootIds = rowArray.Select(row => row.RootProjectId ?? row.Id).Concat(rowArray.Select(row => row.Id)).Distinct().ToArray();
        var assignments = (await connection.QueryAsync<ProjectAssignmentRow>(new CommandDefinition(
            "SELECT project_id,username,assignment_type FROM project_assignment WHERE project_id IN @ProjectIds ORDER BY username",
            new { ProjectIds = rootIds }, transaction, cancellationToken: cancellationToken))).ToArray();
        if (!includeStatistics) return rowArray.Select(row => MapProject(row, serials.GetValueOrDefault(row.Id, []), responsibles.GetValueOrDefault(row.Id), assignments)).ToArray();
        var activityRows = (await connection.QueryAsync<ProjectActivityRow>(new CommandDefinition(
            """
            SELECT p.id project_id,
                   0 document_count, 0 model_document_count, 0 drawing_document_count,
                   MAX(current_root_document.checked_out_by) root_document_checked_out_by,
                   MAX(CASE WHEN package.state='Draft' THEN 1 ELSE 0 END) has_draft,
                   MAX(CASE WHEN package.state IN ('ProcessReview','Approval') THEN 1 ELSE 0 END) has_pending_approval,
                   MAX(CASE WHEN package.state='Rejected' THEN 1 ELSE 0 END) has_rejected_approval,
                   MAX(CASE WHEN package.state='Publishing' THEN 1 ELSE 0 END) is_publishing,
                   MAX(CASE WHEN package.state='PublishFailed' THEN 1 ELSE 0 END) has_publish_failure,
                   MAX(CASE WHEN package.state='Published' THEN package.published_at END) latest_published_at,
                   MAX(CASE WHEN package.state='Published' AND package.release_scope IN ('StandardFormal','StandardSupplement','StandardLongLead',
                       'ElectricalFormal','ElectricalSupplement','ElectricalLongLead') THEN package.published_at END) latest_purchased_bom_published_at,
                   MAX(CASE WHEN package.state='Published' AND package.release_scope IN ('NonStandardWithDrawing','NonStandardSupplement','NonStandardLongLead','Nameplate')
                       AND CASE WHEN supply.release_package_id IS NOT NULL THEN
                           COALESCE(JSON_UNQUOTE(JSON_EXTRACT(supply.payload_json,'$.receivedAt')),'') IN ('null','')
                           AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(supply.payload_json,'$.flowStatus')),'Active')='Active'
                       ELSE package.published_at >= tracking_activation.activated_at
                           AND COALESCE((SELECT policy.enabled FROM production_tracking_policy policy
                               WHERE policy.company_id=p.organization_id AND policy.effective_at <= package.published_at
                               ORDER BY policy.effective_at DESC, policy.row_version DESC LIMIT 1),1)=1
                       END
                       THEN 1 ELSE 0 END) has_unreceived_non_standard_release,
                   MAX(CASE WHEN package.state='PublishFailed' OR (package.state IN ('Published','Publishing')
                       AND (package.release_scope IN ('NonStandardLongLead','NonStandardWithDrawing','NonStandardSupplement')
                         OR (package.release_scope='LegacyCombined' AND package.locks_documents=1))
                       AND package.preview_state IN ('Pending','WaitingForServer','Running','Failed')) THEN 1 ELSE 0 END) has_release_attention
              FROM project p
              LEFT JOIN project_reference_root current_root ON current_root.project_id=p.id
              LEFT JOIN reference_snapshot current_snapshot ON current_snapshot.id=current_root.reference_snapshot_id AND current_snapshot.project_id=p.id
              LEFT JOIN document current_root_document ON current_root_document.id=current_snapshot.root_document_id AND current_root_document.project_id=p.id
              LEFT JOIN release_package package ON package.project_id=p.id
              LEFT JOIN production_tracking_state supply ON supply.release_package_id=package.id AND supply.project_id=p.id AND supply.company_id=p.organization_id
              LEFT JOIN production_tracking_activation tracking_activation ON tracking_activation.id=1
             WHERE p.id IN @ProjectIds
             GROUP BY p.id
            """,
            new { ProjectIds = rowArray.Select(row => row.Id).ToArray() }, transaction, cancellationToken: cancellationToken))).ToArray();
        var activity = activityRows.ToDictionary(item => item.ProjectId);
        var documentCounts = await LoadReferenceDocumentCountsAsync(connection, transaction, rowArray, cancellationToken, fullList);
        return rowArray.Select(row => MapProject(row, serials.GetValueOrDefault(row.Id, []), responsibles.GetValueOrDefault(row.Id),
            assignments, activity.GetValueOrDefault(row.Id)) with
        {
            DocumentCount = documentCounts[row.Id].All,
            ModelDocumentCount = documentCounts[row.Id].Model,
            DrawingDocumentCount = documentCounts[row.Id].Drawing,
        }).ToArray();
    }

    private static string BuildBusinessStatus(ProjectActivityRow activity)
    {
        var statuses = new List<string>();
        if (!string.IsNullOrWhiteSpace(activity.RootDocumentCheckedOutBy)) statuses.Add("编辑中");
        if (activity.HasDraft) statuses.Add("待提交");
        if (activity.HasPendingApproval) statuses.Add("待审批");
        if (activity.HasRejectedApproval) statuses.Add("审批退回");
        if (activity.IsPublishing) statuses.Add("发布中");
        if (activity.HasPublishFailure) statuses.Add("发布失败");
        return statuses.Count == 0 ? "正常" : string.Join("、", statuses);
    }

    private static string? FindSingleAssignment(IReadOnlyList<ProjectAssignmentRow>? assignments, Guid projectId, ProjectAssignmentType type) =>
        assignments?.FirstOrDefault(item => item.ProjectId == projectId && item.AssignmentType == type.ToString())?.Username;

    private static IReadOnlyList<string> FindAssignments(IReadOnlyList<ProjectAssignmentRow>? assignments, Guid projectId, ProjectAssignmentType type) =>
        assignments?.Where(item => item.ProjectId == projectId && item.AssignmentType == type.ToString()).Select(item => item.Username).ToArray() ?? [];

    private static IReadOnlyDictionary<string, string> FindPhaseOwners(IReadOnlyList<ProjectAssignmentRow>? assignments, Guid projectId) =>
        assignments?.Where(item => item.ProjectId == projectId && item.AssignmentType.StartsWith("PhaseOwner:", StringComparison.Ordinal))
            .GroupBy(item => item.AssignmentType["PhaseOwner:".Length..], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => string.Join('、', group.Select(item => item.Username).Distinct(StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase)
        ?? new Dictionary<string, string>();

    private async Task<IReadOnlyList<Project>> ApplyCapabilitiesAsync(IReadOnlyList<Project> projects, string actor, CancellationToken cancellationToken)
    {
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(this, projects.Select(project => project.Id).ToArray(), projects, actor, cancellationToken);
        return projects.Where(project => grants.TryGetValue(project.Id, out var grant) && grant.Allows(PermissionCodes.ProjectView))
            .Select(project => AuthorizationPolicy.ApplyCapabilities(grants[project.Id])).ToArray();
    }

    private static Project BuildNumberedProject(
        Guid id, string code, string name, string? projectAlias, Guid organizationId, string organizationName,
        string projectTypeCode, int equipmentTypeCode, string customerCode, string customerName,
        int customerProjectSequence, string deviceModel, DateOnly? signedDate, int quantity,
        Guid? parentProjectId, int? childSequence, string owner, string vaultLocation, string releaseLocation,
        string projectCompanyCode, IReadOnlyList<int> serialSequences) =>
        new(id, code, name, owner, vaultLocation, releaseLocation, true)
        {
            ProjectAlias = projectAlias,
            OrganizationId = organizationId,
            OrganizationName = organizationName,
            ProjectTypeCode = projectTypeCode,
            EquipmentTypeCode = equipmentTypeCode,
            CustomerCode = customerCode,
            CustomerName = customerName,
            CustomerProjectSequence = customerProjectSequence,
            DeviceModel = deviceModel,
            SignedDate = signedDate,
            Quantity = quantity,
            ParentProjectId = parentProjectId,
            ChildSequence = childSequence,
            SerialNumbers = serialSequences.Select(value => $"{projectCompanyCode}{value:D7}").ToArray()
        };

    private static string BuildModelSuffixFromCode(string code)
    {
        var segments = code.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(segment => int.TryParse(segment, out var value) ? value.ToString("D2") : segment)
            .ToArray();
        return segments.Length == 0 ? "00" : string.Join('-', segments);
    }

    private static int? TryRecoverCustomerProjectSequence(string? deviceModel, string? customerCode)
    {
        if (string.IsNullOrWhiteSpace(deviceModel) || string.IsNullOrWhiteSpace(customerCode)) return null;
        var marker = $"-{customerCode}-";
        var start = deviceModel.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += marker.Length;
        var end = deviceModel.IndexOf('-', start);
        if (end < 0 || !int.TryParse(deviceModel[start..end], out var sequence) || sequence is < 1 or > 999) return null;
        return sequence;
    }

    private static async Task InsertNumberedProjectAsync(MySqlConnection connection, DbTransaction transaction, Project project, DateTime now, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO project(id,code,name,project_alias,organization_id,project_type_code,equipment_type_code,customer_code,customer_name,
                customer_project_sequence,device_model,signed_date,is_special_initiation,source_application_id,source_application_number,delivery_date,historical_updated_date,historical_remarks,quantity,parent_project_id,root_project_id,child_sequence,bom_item_category_code,
                owner,vault_location,release_location,
                is_active,row_version,created_at,updated_at)
            VALUES(@Id,@Code,@Name,@ProjectAlias,@OrganizationId,@ProjectTypeCode,@EquipmentTypeCode,@CustomerCode,@CustomerName,
                @CustomerProjectSequence,@DeviceModel,@SignedDate,@IsSpecialInitiation,@SourceApplicationId,@SourceApplicationNumber,@DeliveryDate,@HistoricalUpdatedDate,@HistoricalRemarks,@Quantity,@ParentProjectId,@RootProjectId,@ChildSequence,@BomItemCategoryCode,
                @Owner,@VaultLocation,@ReleaseLocation,
                1,1,@Now,@Now)
            """,
            new
            {
                project.Id, project.Code, project.Name, project.ProjectAlias, project.OrganizationId, project.ProjectTypeCode,
                project.EquipmentTypeCode, project.CustomerCode, project.CustomerName, project.CustomerProjectSequence,
                project.DeviceModel, SignedDate = project.SignedDate?.ToDateTime(TimeOnly.MinValue), project.Quantity,
                project.IsSpecialInitiation, project.SourceApplicationId, project.SourceApplicationNumber, DeliveryDate = project.DeliveryDate?.ToDateTime(TimeOnly.MinValue),
                HistoricalUpdatedDate = project.HistoricalUpdatedDate?.ToDateTime(TimeOnly.MinValue), project.HistoricalRemarks,
                project.ParentProjectId, project.RootProjectId, project.ChildSequence, project.BomItemCategoryCode,
                project.Owner, project.VaultLocation, project.ReleaseLocation, Now = now
            }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_serial_number(project_id,sequence_no,serial_number) VALUES(@ProjectId,@Sequence,@SerialNumber)",
            project.SerialNumbers.Select((serial, index) => new { ProjectId = project.Id, Sequence = index + 1, SerialNumber = serial }),
            transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_responsible(project_id,username,assigned_at) VALUES(@ProjectId,@Username,@Now)",
            project.ResponsibleUsers.Select(username => new { ProjectId = project.Id, Username = username, Now = now }),
            transaction, cancellationToken: cancellationToken));
    }

    private const string UsedProjectNumberFloorSql = """
        COALESCE(MAX(CAST(RIGHT(p.code,5) AS UNSIGNED)),0)
        FROM project p JOIN project_organization o ON o.id=p.organization_id
        WHERE p.organization_id=@OrganizationId AND p.parent_project_id IS NULL
          AND LEFT(p.code,CHAR_LENGTH(CONCAT(@ProjectTypeCode,o.project_company_code)))=CONCAT(@ProjectTypeCode,o.project_company_code)
          AND CHAR_LENGTH(p.code)=CHAR_LENGTH(CONCAT(@ProjectTypeCode,o.project_company_code))+5 AND RIGHT(p.code,5) REGEXP '^[0-9]{5}$'
        """;

    private const string AvailableReleasedProjectNumberSql = """
        SELECT r.sequence_value FROM released_project_type_number r
        JOIN project_organization o ON o.id=r.organization_id
        WHERE r.organization_id=@OrganizationId AND r.project_type_code=@ProjectTypeCode
          AND NOT EXISTS(SELECT 1 FROM project p WHERE p.code=CONCAT(@ProjectTypeCode,o.project_company_code,LPAD(r.sequence_value,5,'0')))
        ORDER BY r.sequence_value LIMIT 1
        """;

    private static async Task<int> ReserveProjectNumberAsync(MySqlConnection connection, DbTransaction transaction, Guid organizationId, string projectTypeCode, CancellationToken cancellationToken)
    {
        var parameters = new { OrganizationId = organizationId, ProjectTypeCode = projectTypeCode.ToUpperInvariant() };
        // 调用方已锁定所属公司；各类型独立续号，并从完整历史项目号恢复下限。
        await connection.ExecuteAsync(new CommandDefinition($"""
            INSERT INTO project_type_number_counter(organization_id,project_type_code,current_value)
            SELECT @OrganizationId,@ProjectTypeCode,{UsedProjectNumberFloorSql}
            ON DUPLICATE KEY UPDATE current_value=GREATEST(project_type_number_counter.current_value,VALUES(current_value))
            """, parameters, transaction, cancellationToken: cancellationToken));
        var last = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT current_value FROM project_type_number_counter WHERE organization_id=@OrganizationId AND project_type_code=@ProjectTypeCode FOR UPDATE", parameters, transaction, cancellationToken: cancellationToken));
        var released = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            AvailableReleasedProjectNumberSql + " FOR UPDATE", parameters, transaction, cancellationToken: cancellationToken));
        var next = ProjectNumberAllocation.SelectMainSequence(projectTypeCode, last, released);
        if (released is not null)
        {
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM released_project_type_number WHERE organization_id=@OrganizationId AND project_type_code=@ProjectTypeCode AND sequence_value=@Sequence",
                new { parameters.OrganizationId, parameters.ProjectTypeCode, Sequence = released.Value }, transaction, cancellationToken: cancellationToken));
            return released.Value;
        }
        await connection.ExecuteAsync(new CommandDefinition("UPDATE project_type_number_counter SET current_value=@Next WHERE organization_id=@OrganizationId AND project_type_code=@ProjectTypeCode",
            new { parameters.OrganizationId, parameters.ProjectTypeCode, Next = next }, transaction, cancellationToken: cancellationToken));
        // 保留旧版管理接口的汇总最大值；该值不再参与任何类型的自动取号。
        await connection.ExecuteAsync(new CommandDefinition("INSERT INTO project_number_counter(organization_id,current_value) VALUES(@OrganizationId,@Next) ON DUPLICATE KEY UPDATE current_value=GREATEST(current_value,@Next)",
            new { parameters.OrganizationId, Next = next }, transaction, cancellationToken: cancellationToken));
        return next;
    }

    private static async Task<int> ReserveCustomerProjectNumberAsync(MySqlConnection connection, DbTransaction transaction, Guid organizationId, string customerCode, CancellationToken cancellationToken)
    {
        var released = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT sequence_value FROM released_customer_project_number WHERE organization_id=@OrganizationId AND customer_code=@CustomerCode ORDER BY sequence_value LIMIT 1 FOR UPDATE",
            new { OrganizationId = organizationId, CustomerCode = customerCode }, transaction, cancellationToken: cancellationToken));
        if (released is not null)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM released_customer_project_number WHERE organization_id=@OrganizationId AND customer_code=@CustomerCode AND sequence_value=@Sequence",
                new { OrganizationId = organizationId, CustomerCode = customerCode, Sequence = released.Value }, transaction, cancellationToken: cancellationToken));
            return released.Value;
        }
        await connection.ExecuteAsync(new CommandDefinition("INSERT IGNORE INTO customer_project_counter(organization_id,customer_code,current_value) VALUES(@OrganizationId,@CustomerCode,0)", new { OrganizationId = organizationId, CustomerCode = customerCode }, transaction, cancellationToken: cancellationToken));
        var last = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT current_value FROM customer_project_counter WHERE organization_id=@OrganizationId AND customer_code=@CustomerCode FOR UPDATE", new { OrganizationId = organizationId, CustomerCode = customerCode }, transaction, cancellationToken: cancellationToken));
        if (last >= 999) throw new PdmRuleException("该客户的3位项目流水号已用尽。");
        var next = last + 1;
        await connection.ExecuteAsync(new CommandDefinition("UPDATE customer_project_counter SET current_value=@Next WHERE organization_id=@OrganizationId AND customer_code=@CustomerCode", new { OrganizationId = organizationId, CustomerCode = customerCode, Next = next }, transaction, cancellationToken: cancellationToken));
        return next;
    }

    private static async Task<IReadOnlyList<int>> ReserveSerialNumbersAsync(MySqlConnection connection, DbTransaction transaction, Guid organizationId, int quantity, CancellationToken cancellationToken)
    {
        var serials = (await connection.QueryAsync<int>(new CommandDefinition(
            "SELECT sequence_value FROM released_serial_number WHERE organization_id=@OrganizationId ORDER BY sequence_value LIMIT @Quantity FOR UPDATE",
            new { OrganizationId = organizationId, Quantity = quantity }, transaction, cancellationToken: cancellationToken))).ToList();
        if (serials.Count > 0)
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM released_serial_number WHERE organization_id=@OrganizationId AND sequence_value IN @Sequences",
                new { OrganizationId = organizationId, Sequences = serials }, transaction, cancellationToken: cancellationToken));
        var remaining = quantity - serials.Count;
        if (remaining == 0) return serials;
        await connection.ExecuteAsync(new CommandDefinition("INSERT IGNORE INTO serial_number_counter(organization_id,current_value) VALUES(@OrganizationId,0)", new { OrganizationId = organizationId }, transaction, cancellationToken: cancellationToken));
        var last = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT current_value FROM serial_number_counter WHERE organization_id=@OrganizationId FOR UPDATE", new { OrganizationId = organizationId }, transaction, cancellationToken: cancellationToken));
        if (last > 9999999 - remaining) throw new PdmRuleException("该组织的7位序列流水号余额不足。");
        var next = last + remaining;
        await connection.ExecuteAsync(new CommandDefinition("UPDATE serial_number_counter SET current_value=@Next WHERE organization_id=@OrganizationId", new { OrganizationId = organizationId, Next = next }, transaction, cancellationToken: cancellationToken));
        serials.AddRange(Enumerable.Range(last + 1, remaining));
        return serials;
    }

    private static bool TryParseProjectSequence(string code, string? projectTypeCode, string projectCompanyCode, out int sequence)
    {
        sequence = 0;
        var prefix = $"{projectTypeCode}{projectCompanyCode}";
        var number = code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? code[prefix.Length..] : string.Empty;
        return number.Length == 5 && int.TryParse(number, out sequence);
    }

    private static bool TryParseSerialSequence(string serialNumber, string projectCompanyCode, out int sequence)
    {
        sequence = 0;
        var number = serialNumber.StartsWith(projectCompanyCode, StringComparison.OrdinalIgnoreCase)
            ? serialNumber[projectCompanyCode.Length..]
            : string.Empty;
        return number.Length == 7 && int.TryParse(number, out sequence);
    }

    private static PdmDocument MapDocument(DocumentRow row, string? displayName = null) =>
        new(row.Id, row.ProjectId, row.DrawingNumber, displayName ?? row.Name, row.FileName, Enum.Parse<DocumentKind>(row.Kind), Enum.Parse<DocumentLifecycleState>(row.LifecycleState), RevisionLabel.Parse(row.RevisionLabel), row.CheckedOutBy, AsUtc(row.UpdatedAt))
        {
            RowVersion = row.RowVersion > 0 ? row.RowVersion : 1,
            FolderId = row.FolderId,
            StoredVersionCount = row.StoredVersionCount,
            DrawingVersionNumber = row.DrawingVersionNumber,
            PublishedVersion = row.PublishedVersion ?? "未发布",
            CheckedOutAt = AsNullableUtc(row.CheckedOutAt),
            CheckoutSessionId = row.CheckoutSessionId,
            CheckoutMachine = row.CheckoutMachine,
            CheckoutLastHeartbeatAt = AsNullableUtc(row.CheckoutLastHeartbeatAt),
            CheckoutLeaseExpiresAt = AsNullableUtc(row.CheckoutLeaseExpiresAt),
            CheckoutReleaseRequestedBy = row.CheckoutReleaseRequestedBy,
            CheckoutReleaseRequestedAt = AsNullableUtc(row.CheckoutReleaseRequestedAt),
            CheckoutReleaseRequestReason = row.CheckoutReleaseRequestReason,
            DeletedAt = AsNullableUtc(row.DeletedAt),
            DeletedBy = row.DeletedBy,
            DeleteReason = row.DeleteReason,
            PurgedAt = AsNullableUtc(row.PurgedAt)
        };

    private static async Task<string> GetBomNamePropertyAsync(DbConnection connection, CancellationToken cancellationToken) =>
        await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key='bom_name_property'",
            cancellationToken: cancellationToken)) ?? "物料名称";

    private string ResolveDocumentDisplayName(DocumentRow row, string configuredNameProperty)
    {
        return DocumentDisplayNameResolver.Resolve(row.Name, row.DrawingNumber, ParseLatestProperties(row), configuredNameProperty);
    }

    private static IReadOnlyDictionary<string, string?> ParseLatestProperties(DocumentRow row)
    {
        if (string.IsNullOrWhiteSpace(row.LatestPropertySnapshotJson))
            return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string?>>(row.LatestPropertySnapshotJson)
                ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            // A damaged legacy snapshot must not prevent the document list from loading.
            return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static DateTimeOffset AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTimeOffset? AsNullableUtc(DateTime? value) => value is null ? null : AsUtc(value.Value);

    private static string? SerializeInventoryReplacementOriginals(BomItem item) =>
        BomInventoryReplacement.ReadOriginals(item) is { Count: > 0 } originals ? JsonSerializer.Serialize(originals) : null;

    // 新写入的普通物料会将两类空配套清单都存为 []。其余历史数据沿用原来的 JSON 校验。
    private static MaterialRelationAllocation[] ReadBomAllocations(string? json) =>
        json == "[]" || string.IsNullOrWhiteSpace(json) ? []
            : JsonSerializer.Deserialize<MaterialRelationAllocation[]>(json, JsonSerializerOptions.Web) ?? [];

    private static BomItem MapBomItem(BomRow row) => BomInventoryReplacement.WithOriginals(
        new BomItem(row.Id, row.ProjectId, Enum.Parse<BomKind>(row.BomKind), row.SequenceNo, row.DrawingNumber, row.Name, row.Quantity, row.Unit, row.Material, row.Specification, row.RevisionLabel, row.IsComplete)
        {
            Remark = row.Remark,
            Brand = row.Brand,
            SurfaceTreatment = row.SurfaceTreatment,
            HeatTreatment = row.HeatTreatment,
            Weight = row.Weight,
            IsWearPart = row.IsWearPart,
            ImpactStage = row.ImpactStage,
            InventoryReplacementMaterialCode = row.InventoryReplacementMaterialCode,
            SourceDocumentId = row.SourceDocumentId,
            SourceConfiguration = row.SourceConfiguration,
            SourceInstancePath = row.SourceInstancePath,
            ParentDrawingNumber = row.ParentDrawingNumber,
            RelationMainBomItemId = row.RelationMainBomItemId,
            IsSummaryQuantity = row.IsSummaryQuantity,
            SourceQuantityState = string.IsNullOrWhiteSpace(row.SourceQuantityStateJson) ? null : JsonSerializer.Deserialize<BomSourceQuantityState>(row.SourceQuantityStateJson),
            MasterFilledFields = (BomMasterFields)row.MasterFilledFields,
            CopiedFromBomItemId = row.CopiedFromBomItemId,
            CopiedFromReleasePackageId = row.CopiedFromReleasePackageId,
            EngineeringKitRelationAllocations = ReadBomAllocations(row.EngineeringKitRelationAllocationsJson),
            RelationAllocations = ReadBomAllocations(row.RelationAllocationsJson),
            EngineeringKitReferenceId = row.EngineeringKitReferenceId,
            EngineeringKitId = row.EngineeringKitId,
            EngineeringKitRevisionId = row.EngineeringKitRevisionId,
            EngineeringKitCode = row.EngineeringKitCode,
            EngineeringKitVersionNumber = row.EngineeringKitVersionNo,
            EngineeringKitComponentId = row.EngineeringKitComponentId,
            EngineeringKitComponentOptional = row.EngineeringKitComponentOptional,
            Source = row.ItemSource,
            IsManuallyOverridden = row.IsManuallyOverridden,
            IsPendingRemoval = row.IsPendingRemoval,
            IsPendingClassification = row.IsPendingClassification,
            IsManualUnmatched = row.IsManualUnmatched,
            IsManuallyRetained = row.IsManuallyRetained,
            IsManuallyExcluded = row.IsManuallyExcluded,
            IsReleaseExcluded = row.IsReleaseExcluded,
            ReleaseExclusionReason = row.ReleaseExclusionReason,
            ReconciliationStatus = row.ReconciliationStatus,
            ReconciliationNote = row.ReconciliationNote,
            ReconciliationUpdatedBy = row.ReconciliationUpdatedBy,
            ReconciliationUpdatedAt = AsNullableUtc(row.ReconciliationUpdatedAt),
            DeletedAt = AsNullableUtc(row.DeletedAt),
            DeletedBy = row.DeletedBy,
            DeleteReason = row.DeleteReason,
            PropertyWritebackStatus = string.IsNullOrWhiteSpace(row.PropertyWritebackStatus) ? null : Enum.Parse<CadPropertyWritebackStatus>(row.PropertyWritebackStatus)
        }, row.InventoryReplacementOriginalMaterialCodes is { Length: > 0 } json ? JsonSerializer.Deserialize<string[]>(json) ?? [] : []);

    private CadPropertyWriteback MapCadPropertyWriteback(CadPropertyWritebackRow row) =>
        new(row.Id, row.ProjectId, row.BomItemId, row.SourceDocumentId, row.SourceConfiguration, row.ExpectedVersionId, row.ExpectedRevision,
            JsonSerializer.Deserialize<Dictionary<string, string?>>(row.PropertyPayload, jsonOptions) ?? new Dictionary<string, string?>(),
            Enum.Parse<CadPropertyWritebackStatus>(row.Status), row.RequestedBy, AsUtc(row.RequestedAt))
        {
            StartedAt = AsNullableUtc(row.StartedAt),
            CompletedAt = AsNullableUtc(row.CompletedAt),
            ResultVersionId = row.ResultVersionId,
            LastError = row.LastError
        };

    private static async Task<ReleasePackage> MapReleasePackageAsync(DbConnection connection, DbTransaction? transaction, ReleasePackageRow row, CancellationToken cancellationToken)
    {
        var taskRows = await connection.QueryAsync<ApprovalTaskRow>(new CommandDefinition(
            """
            SELECT id, release_package_id, stage, step_order, step_name, assignee, decision_by, decision_value, decision_comment, decided_at, is_emergency_substitute, emergency_reason, participants_json
            FROM approval_task WHERE release_package_id = @PackageId ORDER BY step_order
            """,
            new { PackageId = row.Id },
            transaction,
            cancellationToken: cancellationToken));
        return MapReleasePackage(row, taskRows);
    }

    private static ReleasePackage MapReleasePackage(ReleasePackageRow row, IEnumerable<ApprovalTaskRow> taskRows)
    {
        var tasks = taskRows.Select(task => new ApprovalTask(
            task.Id,
            task.ReleasePackageId,
            Enum.Parse<ApprovalStage>(task.Stage),
            task.Assignee,
            task.DecisionBy,
            task.DecisionValue is null ? null : Enum.Parse<ApprovalDecision>(task.DecisionValue),
            task.DecisionComment,
            task.DecidedAt is null ? null : new DateTimeOffset(DateTime.SpecifyKind(task.DecidedAt.Value, DateTimeKind.Utc)))
        {
            StepOrder = task.StepOrder,
            StepName = task.StepName,
            IsEmergencySubstitute = task.IsEmergencySubstitute,
            EmergencyReason = task.EmergencyReason,
            Participants = ApprovalGroupJson.Read(task.ParticipantsJson)
        }).ToArray();
        return new ReleasePackage(
            row.Id,
            row.ProjectId,
            row.PackageNumber,
            Enum.Parse<ReleasePackageState>(row.State),
            row.ReferenceSnapshotId,
            row.MechanicalBomRevision,
            row.ElectricalBomRevision,
            tasks,
            DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
            row.PublishedAt is null ? null : new DateTimeOffset(DateTime.SpecifyKind(row.PublishedAt.Value, DateTimeKind.Utc)),
            row.PublishedPath)
        {
            RowVersion = row.RowVersion,
            RootDocumentId = row.ScopeRootDocumentId,
            EnablesHistoricalBomSync = row.EnablesHistoricalBomSync,
            StandardBomVersionId = row.StandardBomVersionId,
            NonStandardBomVersionId = row.NonStandardBomVersionId,
            ElectricalBomVersionId = row.ElectricalBomVersionId,
            StandardBomRevision = row.StandardBomRevision,
            NonStandardBomRevision = row.NonStandardBomRevision,
            StandardBomSnapshot = JsonSerializer.Deserialize<List<BomItem>>(row.StandardBomSnapshotJson, JsonSerializerOptions.Web) ?? [],
            NonStandardBomSnapshot = JsonSerializer.Deserialize<List<BomItem>>(row.NonStandardBomSnapshotJson, JsonSerializerOptions.Web) ?? [],
            ChangeNumber = row.ChangeNumber,
            ChangeReason = row.ChangeReason,
            DrawingPriority = row.DrawingPriority,
            DrawingRequiredOn = row.DrawingRequiredOn.HasValue ? DateOnly.FromDateTime(row.DrawingRequiredOn.Value) : null,
            DrawingDeliveryOverrides = JsonSerializer.Deserialize<Dictionary<Guid, DrawingDeliveryOverride>>(
                row.DrawingDeliveryOverridesJson ?? "{}", JsonSerializerOptions.Web) ?? new Dictionary<Guid, DrawingDeliveryOverride>(),
            BomItemDeliveryOverrides = JsonSerializer.Deserialize<Dictionary<Guid, DrawingDeliveryOverride>>(
                row.BomItemDeliveryOverridesJson ?? "{}", JsonSerializerOptions.Web) ?? new Dictionary<Guid, DrawingDeliveryOverride>(),
            ChangeReasonSelections = ReadChangeReasonSelections(row.ChangeReasonSelectionsJson),
            FormalSupplementPolicySnapshotted = row.FormalSupplementPolicySnapshotted,
            FormalSupplementMaximumCount = row.FormalSupplementMaximumCount,
            FormalSupplementValidDays = row.FormalSupplementValidDays,
            EffectiveSerialFrom = row.EffectiveSerialFrom,
            EffectiveSerialTo = row.EffectiveSerialTo,
            MechanicalBomSnapshot = JsonSerializer.Deserialize<List<BomItem>>(row.MechanicalBomSnapshotJson, JsonSerializerOptions.Web) ?? [],
            ElectricalBomSnapshot = JsonSerializer.Deserialize<List<BomItem>>(row.ElectricalBomSnapshotJson, JsonSerializerOptions.Web) ?? [],
            PublishError = row.PublishError,
            PreviewState = string.IsNullOrWhiteSpace(row.PreviewState) ? "None" : row.PreviewState,
            PreviewError = row.PreviewError,
            PreviewAttempts = row.PreviewAttempts,
            PreviewUpdatedAt = row.PreviewUpdatedAt.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(row.PreviewUpdatedAt.Value, DateTimeKind.Utc)) : null,
            Scope = Enum.Parse<ReleaseScope>(row.ReleaseScope),
            WorkflowCode = row.WorkflowCode,
            WorkflowVersion = row.WorkflowVersion,
            EmergencyRoleCodes = string.IsNullOrWhiteSpace(row.EmergencyRolesJson) ? null : JsonSerializer.Deserialize<string[]>(row.EmergencyRolesJson, JsonSerializerOptions.Web),
            SelectedBomItemIds = JsonSerializer.Deserialize<List<Guid>>(row.SelectedBomItemIdsJson, JsonSerializerOptions.Web) ?? [],
            ConfirmedRemovedBomItemIds = JsonSerializer.Deserialize<List<Guid>>(row.ConfirmedRemovedBomItemIdsJson ?? "[]", JsonSerializerOptions.Web) ?? [],
            ElectricalDrawingFiles = row.ElectricalDrawingFilesJson is null ? [] : JsonSerializer.Deserialize<ElectricalDrawingReleaseFile[]>(row.ElectricalDrawingFilesJson, JsonSerializerOptions.Web) ?? [],
            VersionBindings = row.VersionBindingsJson is null ? null : JsonSerializer.Deserialize<List<ReleaseVersionBinding>>(row.VersionBindingsJson, JsonSerializerOptions.Web),
            RelatedOplIssueIds = row.RelatedOplIssueIdsJson is null ? [] : JsonSerializer.Deserialize<List<Guid>>(row.RelatedOplIssueIdsJson) ?? [],
            DrawingDocumentCount = row.DrawingDocumentCount,
            CreatesManufacturingBaseline = row.CreatesManufacturingBaseline,
            LocksDocuments = row.LocksDocuments,
            DrawingReview = row.DrawingReviewJson is null ? null : JsonSerializer.Deserialize<ReleaseDrawingReview>(row.DrawingReviewJson, JsonSerializerOptions.Web),
            PdfTitleBlockSnapshot = row.PdfTitleBlockSnapshotJson is null ? null : JsonSerializer.Deserialize<PdfTitleBlockSnapshot>(row.PdfTitleBlockSnapshotJson, JsonSerializerOptions.Web),
            PdfDeliveryArtifacts = row.PdfDeliveryArtifactsJson is null ? new Dictionary<Guid, DocumentPreviewArtifact>() : JsonSerializer.Deserialize<Dictionary<Guid, DocumentPreviewArtifact>>(row.PdfDeliveryArtifactsJson, JsonSerializerOptions.Web) ?? new(),
            ModelDeliveryArtifacts = row.ModelDeliveryArtifactsJson is null ? new Dictionary<Guid, DocumentPreviewArtifact>() : JsonSerializer.Deserialize<Dictionary<Guid, DocumentPreviewArtifact>>(row.ModelDeliveryArtifactsJson, JsonSerializerOptions.Web) ?? new(),
            WholeSetMultiplier = row.WholeSetMultiplier,
            SetSelection = row.ReleaseSetSelectionJson is null ? null : JsonSerializer.Deserialize<ReleaseSetSelection>(row.ReleaseSetSelectionJson, JsonSerializerOptions.Web)
        };
    }

    private sealed class ProjectRow
    {
        public Guid Id { get; init; }
        public string Code { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string? ProjectAlias { get; init; }
        public Guid? OrganizationId { get; init; }
        public string? OrganizationName { get; init; }
        public string? ProjectTypeCode { get; init; }
        public int? EquipmentTypeCode { get; init; }
        public string? CustomerCode { get; init; }
        public string? CustomerName { get; init; }
        public int? CustomerProjectSequence { get; init; }
        public string? DeviceModel { get; init; }
        public DateTime? SignedDate { get; init; }
        public bool IsSpecialInitiation { get; init; }
        public Guid? SourceApplicationId { get; init; }
        public string? SourceApplicationNumber { get; init; }
        public DateTime? DeliveryDate { get; init; }
        public DateTime? HistoricalUpdatedDate { get; init; }
        public string? HistoricalRemarks { get; init; }
        public int Quantity { get; init; } = 1;
        public Guid? ParentProjectId { get; init; }
        public Guid? RootProjectId { get; init; }
        public int? ChildSequence { get; init; }
        public string? BomItemCategoryCode { get; init; }
        public string Owner { get; init; } = string.Empty;
        public string VaultLocation { get; init; } = string.Empty;
        public string ReleaseLocation { get; init; } = string.Empty;
        public bool IsActive { get; init; }
        public DateTime? CreatedAt { get; init; }
        public Guid? ExecutionUnitId { get; init; }
        public string? ExecutionUnitName { get; init; }
    }

    private sealed class ProjectActivityRow
    {
        public Guid ProjectId { get; init; }
        public int DocumentCount { get; init; }
        public int ModelDocumentCount { get; init; }
        public int DrawingDocumentCount { get; init; }
        public string? RootDocumentCheckedOutBy { get; init; }
        public bool HasDraft { get; init; }
        public bool HasPendingApproval { get; init; }
        public bool HasRejectedApproval { get; init; }
        public bool IsPublishing { get; init; }
        public bool HasPublishFailure { get; init; }
        public bool HasReleaseAttention { get; init; }
        public DateTime? LatestPublishedAt { get; init; }
        public DateTime? LatestPurchasedBomPublishedAt { get; init; }
        public bool HasUnreceivedNonStandardRelease { get; init; }
    }

    private sealed class WhereUsedSnapshotRow
    {
        public Guid ProjectId { get; init; }
        public string ProjectCode { get; init; } = string.Empty;
        public string ProjectName { get; init; } = string.Empty;
        public string RootJson { get; init; } = string.Empty;
    }

    private sealed class ProjectOrganizationRow
    {
        public Guid Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public string ProjectCompanyCode { get; init; } = string.Empty;
        public string ModelCompanyCode { get; init; } = string.Empty;
        public string CrmCompanyName { get; init; } = string.Empty;
        public bool IsActive { get; init; }
        public long CurrentProjectSequence { get; init; }
        public long CurrentSerialSequence { get; init; }
    }

    private sealed class ProjectTypeDefinitionRow
    {
        public string Code { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public bool IsActive { get; init; }
    }

    private sealed class EquipmentTypeDefinitionRow
    {
        public int Code { get; init; }
        public string Name { get; init; } = string.Empty;
        public bool IsActive { get; init; }
    }

    private sealed class ProjectSerialRow
    {
        public Guid ProjectId { get; init; }
        public int SequenceNo { get; init; }
        public string SerialNumber { get; init; } = string.Empty;
    }

    private sealed class ProjectResponsibleRow
    {
        public Guid ProjectId { get; init; }
        public string Username { get; init; } = string.Empty;
    }

    private sealed class ProjectAssignmentRow
    {
        public Guid ProjectId { get; init; }
        public string Username { get; init; } = string.Empty;
        public string AssignmentType { get; init; } = string.Empty;
    }

    private sealed class CustomerRow
    {
        public Guid Id { get; init; }
        public string Code { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public bool IsActive { get; init; }
        public string SourceSystem { get; init; } = "legacy";
        public DateTime? LastSyncedAt { get; init; }
    }

    private class DocumentRow
    {
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public Guid? FolderId { get; init; }
        public int? StoredVersionCount { get; init; }
        public int? DrawingVersionNumber { get; init; }
        public string? PublishedVersion { get; init; }
        public string DrawingNumber { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string? LatestPropertySnapshotJson { get; init; }
        public string FileName { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
        public string LifecycleState { get; init; } = string.Empty;
        public string RevisionLabel { get; init; } = string.Empty;
        public string? CheckedOutBy { get; init; }
        public DateTime? CheckedOutAt { get; init; }
        public Guid? CheckoutSessionId { get; init; }
        public string? CheckoutMachine { get; init; }
        public DateTime? CheckoutLastHeartbeatAt { get; init; }
        public DateTime? CheckoutLeaseExpiresAt { get; init; }
        public string? CheckoutReleaseRequestedBy { get; init; }
        public DateTime? CheckoutReleaseRequestedAt { get; init; }
        public string? CheckoutReleaseRequestReason { get; init; }
        public long RowVersion { get; init; }
        public DateTime UpdatedAt { get; init; }
        public DateTime? DeletedAt { get; init; }
        public string? DeletedBy { get; init; }
        public string? DeleteReason { get; init; }
        public DateTime? PurgedAt { get; init; }
    }

    private sealed class DocumentFingerprintRow : DocumentRow
    {
        public string? SourceFingerprintSha256 { get; init; }
    }

    private sealed class RegistrationFingerprintRow
    {
        public Guid Id { get; init; }
        public string FileName { get; init; } = string.Empty;
        public string? SourceFingerprintSha256 { get; init; }
    }

    private sealed class BomRow
    {
        public long RowVersion { get; init; }
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public string BomKind { get; init; } = string.Empty;
        public int SequenceNo { get; init; }
        public string DrawingNumber { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public decimal Quantity { get; init; }
        public string Unit { get; init; } = string.Empty;
        public string? Material { get; init; }
        public string? Specification { get; init; }
        public string? Remark { get; init; }
        public string? Brand { get; init; }
        public string? SurfaceTreatment { get; init; }
        public string? HeatTreatment { get; init; }
        public string? Weight { get; init; }
        public bool IsWearPart { get; init; }
        public string? ImpactStage { get; init; }
        public string? InventoryReplacementMaterialCode { get; init; }
        public string? InventoryReplacementOriginalMaterialCodes { get; init; }
        public string RevisionLabel { get; init; } = string.Empty;
        public bool IsComplete { get; init; }
        public Guid? SourceDocumentId { get; init; }
        public string? SourceConfiguration { get; init; }
        public string? SourceInstancePath { get; init; }
        public string? ParentDrawingNumber { get; init; }
        public Guid? RelationMainBomItemId { get; init; }
        public string? RelationAllocationsJson { get; init; }
        public string? EngineeringKitRelationAllocationsJson { get; init; }
        public bool IsSummaryQuantity { get; init; }
        public string? SourceQuantityStateJson { get; init; }
        public int MasterFilledFields { get; init; }
        public Guid? CopiedFromBomItemId { get; init; }
        public Guid? CopiedFromReleasePackageId { get; init; }
        public Guid? EngineeringKitReferenceId { get; init; }
        public Guid? EngineeringKitId { get; init; }
        public Guid? EngineeringKitRevisionId { get; init; }
        public string? EngineeringKitCode { get; init; }
        public int? EngineeringKitVersionNo { get; init; }
        public Guid? EngineeringKitComponentId { get; init; }
        public bool EngineeringKitComponentOptional { get; init; }
        public string ItemSource { get; init; } = "Manual";
        public bool IsManuallyOverridden { get; init; }
        public bool IsPendingRemoval { get; init; }
        public bool IsPendingClassification { get; init; }
        public bool IsManualUnmatched { get; init; }
        public bool IsManuallyRetained { get; init; }
        public bool IsManuallyExcluded { get; init; }
        public bool IsReleaseExcluded { get; init; }
        public string? ReleaseExclusionReason { get; init; }
        public string? ReconciliationStatus { get; init; }
        public string? ReconciliationNote { get; init; }
        public string? ReconciliationUpdatedBy { get; init; }
        public DateTime? ReconciliationUpdatedAt { get; init; }
        public DateTime? DeletedAt { get; init; }
        public string? DeletedBy { get; init; }
        public string? DeleteReason { get; init; }
        public string? PropertyWritebackStatus { get; init; }
    }

    private sealed class CadPropertyWritebackRow
    {
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public Guid BomItemId { get; init; }
        public Guid SourceDocumentId { get; init; }
        public string? SourceConfiguration { get; init; }
        public Guid ExpectedVersionId { get; init; }
        public string ExpectedRevision { get; init; } = string.Empty;
        public string PropertyPayload { get; init; } = "{}";
        public string Status { get; init; } = string.Empty;
        public string RequestedBy { get; init; } = string.Empty;
        public DateTime RequestedAt { get; init; }
        public DateTime? StartedAt { get; init; }
        public DateTime? CompletedAt { get; init; }
        public Guid? ResultVersionId { get; init; }
        public string? LastError { get; init; }
    }

    private sealed class BomEmptyDeclarationRow
    {
        public string BomKind { get; init; } = string.Empty;
        public bool DeclaredEmpty { get; init; }
        public string? UpdatedBy { get; init; }
        public DateTime? UpdatedAt { get; init; }
    }

    private sealed class ReleasePackageRow
    {
        public long RowVersion { get; init; }
        public bool EnablesHistoricalBomSync { get; init; }
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public string PackageNumber { get; init; } = string.Empty;
        public string State { get; init; } = string.Empty;
        public string ReleaseScope { get; init; } = Upton.Pdm.Domain.ReleaseScope.LegacyCombined.ToString();
        public string? WorkflowCode { get; init; }
        public int WorkflowVersion { get; init; }
        public string? EmergencyRolesJson { get; init; }
        public string SelectedBomItemIdsJson { get; init; } = "[]";
        public string? ConfirmedRemovedBomItemIdsJson { get; init; }
        public string? DrawingReviewJson { get; init; }
        public string? PdfTitleBlockSnapshotJson { get; init; }
        public string? PdfDeliveryArtifactsJson { get; init; }
        public string? ModelDeliveryArtifactsJson { get; init; }
        public string? ElectricalDrawingFilesJson { get; init; }
        public string? VersionBindingsJson { get; init; }
        public string? RelatedOplIssueIdsJson { get; init; }
        public int DrawingDocumentCount { get; init; }
        public bool CreatesManufacturingBaseline { get; init; }
        public bool LocksDocuments { get; init; }
        public int WholeSetMultiplier { get; init; } = 1;
        public string? ReleaseSetSelectionJson { get; init; }
        public Guid? ReferenceSnapshotId { get; init; }
        public Guid? ScopeRootDocumentId { get; init; }
        public string MechanicalBomRevision { get; init; } = string.Empty;
        public string ElectricalBomRevision { get; init; } = string.Empty;
        public string MechanicalBomSnapshotJson { get; init; } = "[]";
        public string ElectricalBomSnapshotJson { get; init; } = "[]";
        public Guid? StandardBomVersionId { get; init; }
        public Guid? NonStandardBomVersionId { get; init; }
        public Guid? ElectricalBomVersionId { get; init; }
        public string? StandardBomRevision { get; init; }
        public string? NonStandardBomRevision { get; init; }
        public string StandardBomSnapshotJson { get; init; } = "[]";
        public string NonStandardBomSnapshotJson { get; init; } = "[]";
        public string? ChangeNumber { get; init; }
        public string? ChangeReason { get; init; }
        public string DrawingPriority { get; init; } = "Normal";
        public DateTime? DrawingRequiredOn { get; init; }
        public string? DrawingDeliveryOverridesJson { get; init; }
        public string? BomItemDeliveryOverridesJson { get; init; }
        public string? ChangeReasonSelectionsJson { get; init; }
        public bool FormalSupplementPolicySnapshotted { get; init; }
        public int? FormalSupplementMaximumCount { get; init; }
        public int? FormalSupplementValidDays { get; init; }
        public string? EffectiveSerialFrom { get; init; }
        public string? EffectiveSerialTo { get; init; }
        public DateTime? PublishedAt { get; init; }
        public string? PublishedPath { get; init; }
        public string? PublishError { get; init; }
        public string PreviewState { get; init; } = "None";
        public string? PreviewError { get; init; }
        public int PreviewAttempts { get; init; }
        public DateTime? PreviewUpdatedAt { get; init; }
        public DateTime CreatedAt { get; init; }
    }

    private sealed class NativeReferenceIndexRow
    {
        public Guid Id { get; init; }
        public Guid RootDocumentId { get; init; }
        public DateTime CapturedAt { get; init; }
        public string? Configuration { get; init; }
        public string? Revision { get; init; }
    }

    private sealed class ReferenceSnapshotRow
    {
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public Guid RootDocumentId { get; init; }
        public DateTime CapturedAt { get; init; }
        public string CapturedBy { get; init; } = string.Empty;
        public string Sha256 { get; init; } = string.Empty;
        public string RootJson { get; init; } = string.Empty;
    }

    private sealed class ApprovalTaskRow
    {
        public string? ParticipantsJson { get; init; }
        public Guid Id { get; init; }
        public Guid ReleasePackageId { get; init; }
        public string Stage { get; init; } = string.Empty;
        public int StepOrder { get; init; }
        public string? StepName { get; init; }
        public string Assignee { get; init; } = string.Empty;
        public string? DecisionBy { get; init; }
        public string? DecisionValue { get; init; }
        public string? DecisionComment { get; init; }
        public DateTime? DecidedAt { get; init; }
        public bool IsEmergencySubstitute { get; init; }
        public string? EmergencyReason { get; init; }
    }

    private sealed class PendingApprovalTaskRow
    {
        public string ReleaseScope { get; init; } = string.Empty;
        public string? SubmittedBy { get; init; }
        public Guid ProjectId { get; init; }
        public string? ParticipantsJson { get; init; }
        public Guid Id { get; init; }
        public Guid ReleasePackageId { get; init; }
        public string PackageNumber { get; init; } = string.Empty;
        public string Stage { get; init; } = string.Empty;
        public string PackageState { get; init; } = string.Empty;
        public string Assignee { get; init; } = string.Empty;
        public DateTime CreatedAt { get; init; }
    }

    private sealed class UserRow
    {
        public Guid Id { get; init; }
        public string Username { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string PasswordHash { get; init; } = string.Empty;
        public string Role { get; init; } = string.Empty;
        public string? RoleCode { get; init; }
        public Guid? CompanyId { get; init; }
        public bool CrossCompanyView { get; init; }
        public bool IsActive { get; init; }
        public long TokenVersion { get; init; }
        public bool InitialPasswordChangeRequired { get; init; }
        public bool NextLoginPasswordChangeRequired { get; init; }
    }

    private sealed class AuditRow
    {
        public Guid Id { get; init; }
        public DateTime OccurredAt { get; init; }
        public string Actor { get; init; } = string.Empty;
        public string ActionName { get; init; } = string.Empty;
        public string EntityType { get; init; } = string.Empty;
        public string EntityId { get; init; } = string.Empty;
        public string DetailJson { get; init; } = "{}";
    }

    private sealed class ProjectDependencyRow
    {
        public int ChildCount { get; init; }
        public int DocumentCount { get; init; }
        public int BomCount { get; init; }
        public int SnapshotCount { get; init; }
        public int ReleasePackageCount { get; init; }
    }

    private sealed class DeletedProjectNumberRow
    {
        public Guid Id { get; init; }
        public string Code { get; init; } = string.Empty;
        public Guid? OrganizationId { get; init; }
        public Guid? ParentProjectId { get; init; }
        public string? ProjectTypeCode { get; init; }
        public string? CustomerCode { get; init; }
        public int? CustomerProjectSequence { get; init; }
        public string ProjectCompanyCode { get; init; } = string.Empty;
    }
}
