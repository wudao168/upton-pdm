using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    public async Task<OrganizationDirectory> GetOrganizationDirectoryAsync(CancellationToken cancellationToken)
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
            ORDER BY organization.is_active DESC,organization.project_company_code
            """, cancellationToken: cancellationToken));
        var unitRows = await connection.QueryAsync<OrganizationUnitRow>(new CommandDefinition(
            "SELECT id,organization_id,parent_unit_id,code,name,kind,is_active,sort_order,can_manufacture CanManufacture,can_archive_standard_library CanArchiveStandardLibrary FROM organization_unit ORDER BY organization_id,sort_order,name",
            cancellationToken: cancellationToken));
        var membershipRows = await connection.QueryAsync<OrganizationMembershipRow>(new CommandDefinition(
            "SELECT unit_id,username,is_primary FROM organization_membership ORDER BY username,is_primary DESC",
            cancellationToken: cancellationToken));
        var managerRows = await connection.QueryAsync<OrganizationManagerRow>(new CommandDefinition(
            "SELECT unit_id,username,is_primary FROM organization_unit_manager ORDER BY unit_id,is_primary DESC,username",
            cancellationToken: cancellationToken));
        var users = await ListUsersAsync(connection, cancellationToken);
        var companyAccess = (await connection.QueryAsync<UserCompanyAccessRow>(new CommandDefinition(
            "SELECT user_account.username,access_grant.accessible_company_id CompanyId FROM user_company_access access_grant INNER JOIN pdm_user user_account ON user_account.id=access_grant.user_id ORDER BY user_account.username,access_grant.accessible_company_id",
            cancellationToken: cancellationToken))).GroupBy(item => item.Username, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<Guid>)group.Select(item => item.CompanyId).ToArray(), StringComparer.OrdinalIgnoreCase);
        return new OrganizationDirectory(
            organizationRows.Select(MapOrganization).ToArray(),
            unitRows.Select(MapOrganizationUnit).ToArray(),
            membershipRows.Select(row => new OrganizationMembership(row.UnitId, row.Username, row.IsPrimary)).ToArray(),
            managerRows.GroupBy(row => row.UnitId).Select(group => new OrganizationUnitManagers(
                group.Key,
                group.FirstOrDefault(item => item.IsPrimary)?.Username ?? string.Empty,
                group.Where(item => !item.IsPrimary).Select(item => item.Username).ToArray())).ToArray(),
            users.Select(user => new OrganizationDirectoryUser(user.Username, user.DisplayName, user.Role, user.IsActive, user.EffectiveRoleCode, user.CompanyId, user.CrossCompanyView,
                companyAccess.GetValueOrDefault(user.Username, Array.Empty<Guid>()), user.EffectiveRoleCodes)).ToArray());
    }

    public async Task<ProjectOrganization> SaveProjectOrganizationAsync(SaveProjectOrganizationCommand command, CancellationToken cancellationToken)
    {
        var id = command.Id ?? Guid.NewGuid();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (command.Id is null)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO project_organization(id,name,project_company_code,model_company_code,crm_company_name,is_active) VALUES(@Id,@Name,@ProjectCompanyCode,@ModelCompanyCode,@Name,@IsActive)",
                    new { Id = id, command.Name, command.ProjectCompanyCode, command.ModelCompanyCode, command.IsActive }, transaction, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO project_number_counter(organization_id,current_value) VALUES(@Id,0)",
                    new { Id = id }, transaction, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO serial_number_counter(organization_id,current_value) VALUES(@Id,0)",
                    new { Id = id }, transaction, cancellationToken: cancellationToken));
            }
            else
            {
                var affected = await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE project_organization SET name=@Name,project_company_code=@ProjectCompanyCode,model_company_code=@ModelCompanyCode,crm_company_name=@Name,is_active=@IsActive WHERE id=@Id",
                    new { Id = id, command.Name, command.ProjectCompanyCode, command.ModelCompanyCode, command.IsActive }, transaction, cancellationToken: cancellationToken));
                if (affected == 0) throw new PdmNotFoundException("公司不存在。");
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("公司名称、项目号公司代码或设备型号公司代码已经存在。");
        }
        return new ProjectOrganization(id, command.Name, command.ProjectCompanyCode, command.ModelCompanyCode, command.Name, command.IsActive);
    }

    public async Task<OrganizationUnit> SaveOrganizationUnitAsync(SaveOrganizationUnitCommand command, CancellationToken cancellationToken)
    {
        var id = command.Id ?? Guid.NewGuid();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        try
        {
            if (command.Id is null)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO organization_unit(id,organization_id,parent_unit_id,code,name,kind,is_active,sort_order,can_manufacture,can_archive_standard_library,created_at,updated_at)
                    VALUES(@Id,@OrganizationId,@ParentUnitId,@Code,@Name,@Kind,@IsActive,@SortOrder,@CanManufacture,@CanArchiveStandardLibrary,@Now,@Now)
                    """,
                    new { Id = id, command.OrganizationId, command.ParentUnitId, command.Code, command.Name, Kind = command.Kind.ToString(), command.IsActive, command.SortOrder, command.CanManufacture, command.CanArchiveStandardLibrary, Now = now }, cancellationToken: cancellationToken));
            }
            else
            {
                var affected = await connection.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE organization_unit SET organization_id=@OrganizationId,parent_unit_id=@ParentUnitId,code=@Code,name=@Name,
                        kind=@Kind,is_active=@IsActive,sort_order=@SortOrder,can_manufacture=@CanManufacture,can_archive_standard_library=@CanArchiveStandardLibrary,updated_at=@Now WHERE id=@Id
                    """,
                    new { Id = id, command.OrganizationId, command.ParentUnitId, command.Code, command.Name, Kind = command.Kind.ToString(), command.IsActive, command.SortOrder, command.CanManufacture, command.CanArchiveStandardLibrary, Now = now }, cancellationToken: cancellationToken));
                if (affected == 0) throw new PdmNotFoundException("组织单元不存在。");
            }
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            throw new PdmConflictException("同一公司内的完整组织编码已经存在。");
        }
        return new OrganizationUnit(id, command.OrganizationId, command.ParentUnitId, command.Code, command.Name, command.Kind, command.IsActive, command.SortOrder, command.CanManufacture, command.CanArchiveStandardLibrary);
    }

    public Task<OrganizationDirectory> SetOrganizationMembershipsAsync(string username, IReadOnlyList<Guid> unitIds, Guid primaryUnitId, CancellationToken cancellationToken) =>
        WriteMembershipsAsync(username, unitIds, primaryUnitId, null, cancellationToken);

    public Task<OrganizationDirectory> SetManagedMembershipsAsync(string username, IReadOnlyList<Guid> unitIds, Guid primaryUnitId, ManagedUserEditActor actor, CancellationToken cancellationToken) =>
        WriteMembershipsAsync(username, unitIds, primaryUnitId, actor, cancellationToken);

    private async Task<OrganizationDirectory> WriteMembershipsAsync(string username, IReadOnlyList<Guid> unitIds, Guid primaryUnitId, ManagedUserEditActor? actor, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = actor is null ? await connection.BeginTransactionAsync(cancellationToken)
            : await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (actor is not null)
        {
            var (settings, accounts) = await ReadUserAdministrationStateAsync(connection, transaction, cancellationToken);
            var target = ManagedAccountAccess.FindTarget(accounts, username);
            var access = new ManagedAccountAccess(settings, accounts, actor.Username, actor.CompanyId);
            username = target.Username;
            if (unitIds.Count == 0 && primaryUnitId == Guid.Empty)
            {
                access.RequireMembershipClear(target);
                var references = await ReadUserOrganizationReferencesAsync(connection, transaction, [username], cancellationToken);
                if (UserAccountAdministration.OrganizationClearBlocker(target.CompanyId, references[username].ToArray()) is { } blocker)
                    throw new PdmRuleException(blocker);
            }
            else
            {
                access.RequireMembershipEdit(target);
                var valid = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM organization_unit WHERE id IN @UnitIds AND organization_id=@CompanyId AND is_active=1",
                    new { UnitIds = unitIds, target.CompanyId }, transaction, cancellationToken: cancellationToken));
                if (valid != unitIds.Count || !unitIds.Contains(primaryUnitId))
                    throw new PdmRuleException("部门状态或所属公司已变化，请刷新后重试。");
            }
        }
        await DeleteUserMembershipsAsync(connection, transaction, username, cancellationToken);
        if (unitIds.Count > 0)
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO organization_membership(unit_id,username,is_primary,assigned_at) VALUES(@UnitId,@Username,@IsPrimary,@Now)",
                unitIds.Select(unitId => new { UnitId = unitId, Username = username, IsPrimary = unitId == primaryUnitId, Now = now }), transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await GetOrganizationDirectoryAsync(cancellationToken);
    }

    private static Task<int> DeleteUserMembershipsAsync(MySqlConnection connection, MySqlTransaction transaction, string username, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("DELETE FROM organization_membership WHERE username=@Username",
            new { Username = username }, transaction, cancellationToken: ct));

    private sealed class UserCompanyAccessRow
    {
        public string Username { get; init; } = string.Empty;
        public Guid CompanyId { get; init; }
    }

    public async Task<OrganizationDirectory> SetOrganizationUnitManagersAsync(Guid unitId, string primaryManager, IReadOnlyList<string> collaborativeManagers, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var organizationId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT organization_id FROM organization_unit WHERE id=@UnitId AND is_active=1 FOR UPDATE",
            new { UnitId = unitId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("组织不存在或已停用。");
        var managerUsernames = new[] { primaryManager }.Concat(collaborativeManagers)
            .Where(username => !string.IsNullOrWhiteSpace(username))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var username in managerUsernames)
        {
            var membershipOrganizationIds = (await connection.QueryAsync<Guid>(new CommandDefinition(
                "SELECT unit.organization_id FROM organization_membership membership INNER JOIN organization_unit unit ON unit.id=membership.unit_id WHERE membership.username=@Username FOR UPDATE",
                new { Username = username }, transaction, cancellationToken: cancellationToken))).ToArray();
            if (membershipOrganizationIds.Any(item => item != organizationId))
                throw new PdmConflictException("部门负责人已经属于其他公司，不能跨公司任职。");
            var isCurrentMember = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM organization_membership WHERE unit_id=@UnitId AND username=@Username",
                new { UnitId = unitId, Username = username }, transaction, cancellationToken: cancellationToken)) > 0;
            if (!isCurrentMember)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO organization_membership(unit_id,username,is_primary,assigned_at) VALUES(@UnitId,@Username,@IsPrimary,@Now)",
                    new { UnitId = unitId, Username = username, IsPrimary = membershipOrganizationIds.Length == 0, Now = now }, transaction, cancellationToken: cancellationToken));
            }
        }
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM organization_unit_manager WHERE unit_id=@UnitId", new { UnitId = unitId }, transaction, cancellationToken: cancellationToken));
        var managers = (string.IsNullOrWhiteSpace(primaryManager)
                ? Array.Empty<(string Username, bool IsPrimary)>()
                : new[] { (Username: primaryManager, IsPrimary: true) })
            .Concat(collaborativeManagers.Select(username => (Username: username, IsPrimary: false)))
            .ToArray();
        if (managers.Length > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO organization_unit_manager(unit_id,username,is_primary,assigned_at) VALUES(@UnitId,@Username,@IsPrimary,@Now)",
                managers.Select(item => new { UnitId = unitId, item.Username, item.IsPrimary, Now = now }), transaction, cancellationToken: cancellationToken));
        }
        await transaction.CommitAsync(cancellationToken);
        return await GetOrganizationDirectoryAsync(cancellationToken);
    }

    public async Task<Project> UpdateProjectDetailsAsync(Guid projectId, UpdateProjectDetailsCommand command, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var project = await FindProjectAsync(connection, transaction, projectId, cancellationToken)
                ?? throw new PdmNotFoundException("项目不存在。");
            if (project.ParentProjectId is not null)
            {
                var childOrganization = await connection.QuerySingleAsync<ProjectOrganizationRow>(new CommandDefinition(
                    "SELECT id,name,project_company_code,model_company_code,crm_company_name,is_active FROM project_organization WHERE id=@OrganizationId FOR UPDATE",
                    new { project.OrganizationId }, transaction, cancellationToken: cancellationToken));
                var serials = await ResizeProjectSerialsAsync(connection, transaction, project, childOrganization, command.Quantity, cancellationToken);
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE project SET name=@Name,project_alias=@ProjectAlias,quantity=@Quantity,row_version=row_version+1,updated_at=@Now WHERE id=@ProjectId",
                    new { ProjectId = projectId, command.Name, command.ProjectAlias, command.Quantity, Now = now }, transaction, cancellationToken: cancellationToken));
                await ReplaceProjectSerialsAsync(connection, transaction, projectId, serials, cancellationToken);
                var savedChild = await FindProjectAsync(connection, transaction, projectId, cancellationToken)
                    ?? throw new PdmNotFoundException("项目不存在。");
                await transaction.CommitAsync(cancellationToken);
                return savedChild;
            }

            var organizationId = command.OrganizationId ?? throw new PdmRuleException("所属公司不能为空。");
            var equipmentTypeCode = command.EquipmentTypeCode ?? throw new PdmRuleException("设备类型不能为空。");
            var projectTypeCode = command.ProjectTypeCode ?? throw new PdmRuleException("项目类型不能为空。");
            var organization = await connection.QuerySingleOrDefaultAsync<ProjectOrganizationRow>(new CommandDefinition(
                "SELECT id,name,project_company_code,model_company_code,crm_company_name,is_active FROM project_organization WHERE id=@OrganizationId AND is_active=1 FOR UPDATE",
                new { OrganizationId = organizationId }, transaction, cancellationToken: cancellationToken))
                ?? throw new PdmRuleException("所选组织不存在或已停用。");
            var oldOrganization = await connection.QuerySingleAsync<ProjectOrganizationRow>(new CommandDefinition(
                "SELECT id,name,project_company_code,model_company_code,crm_company_name,is_active FROM project_organization WHERE id=@OrganizationId FOR UPDATE",
                new { project.OrganizationId }, transaction, cancellationToken: cancellationToken));
            var customer = command.CustomerId is null
                ? new CustomerRow
                {
                    Code = project.CustomerCode ?? throw new PdmRuleException("项目缺少客户编码。"),
                    Name = project.CustomerName ?? string.Empty,
                    IsActive = true
                }
                : await connection.QuerySingleOrDefaultAsync<CustomerRow>(new CommandDefinition(
                    "SELECT id,code,name,is_active IsActive,source_system SourceSystem,last_synced_at LastSyncedAt FROM pdm_customer WHERE id=@CustomerId AND is_active=1 FOR UPDATE",
                    new { CustomerId = command.CustomerId.Value }, transaction, cancellationToken: cancellationToken))
                    ?? throw new PdmRuleException("所选客户不存在或已停用。");

            var organizationChanged = organization.Id != oldOrganization.Id;
            var codeChanged = organizationChanged || !string.Equals(project.ProjectTypeCode, projectTypeCode, StringComparison.OrdinalIgnoreCase);
            var oldProjectSequence = 0;
            if (codeChanged && !TryParseProjectSequence(project.Code, project.ProjectTypeCode, oldOrganization.ProjectCompanyCode, out oldProjectSequence))
                throw new PdmRuleException("项目号不是系统自动编号，不能变更所属公司或项目类型。");
            var projectSequence = codeChanged
                ? await ReserveProjectNumberAsync(connection, transaction, organization.Id, projectTypeCode, cancellationToken)
                : oldProjectSequence;
            if (codeChanged)
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT IGNORE INTO released_project_type_number(organization_id,project_type_code,sequence_value,released_at) VALUES(@OrganizationId,@ProjectTypeCode,@Sequence,@Now)",
                    new { OrganizationId = oldOrganization.Id, project.ProjectTypeCode, Sequence = oldProjectSequence, Now = now }, transaction, cancellationToken: cancellationToken));

            var existingCustomerSequence = project.CustomerProjectSequence
                ?? TryRecoverCustomerProjectSequence(project.DeviceModel, project.CustomerCode);
            var customerChanged = organizationChanged || !string.Equals(project.CustomerCode, customer.Code, StringComparison.OrdinalIgnoreCase);
            var customerSequence = customerChanged
                ? await ReserveCustomerProjectNumberAsync(connection, transaction, organization.Id, customer.Code, cancellationToken)
                : existingCustomerSequence ?? throw new PdmRuleException("项目缺少客户流水号，且无法从设备型号恢复。请重新选择客户后保存。");
            if (customerChanged && existingCustomerSequence is not null && !string.IsNullOrWhiteSpace(project.CustomerCode))
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT IGNORE INTO released_customer_project_number(organization_id,customer_code,sequence_value,released_at) VALUES(@OrganizationId,@CustomerCode,@Sequence,@Now)",
                    new { OrganizationId = oldOrganization.Id, CustomerCode = project.CustomerCode, Sequence = existingCustomerSequence.Value, Now = now }, transaction, cancellationToken: cancellationToken));

            var treeIds = (await connection.QueryAsync<Guid>(new CommandDefinition(
                "SELECT id FROM project WHERE id=@ProjectId OR root_project_id=@ProjectId ORDER BY code FOR UPDATE",
                new { ProjectId = project.Id }, transaction, cancellationToken: cancellationToken))).ToArray();
            var rootCode = codeChanged ? $"{projectTypeCode}{organization.ProjectCompanyCode}{projectSequence:D5}" : project.Code;
            foreach (var itemId in treeIds)
            {
                var item = await FindProjectAsync(connection, transaction, itemId, cancellationToken)
                    ?? throw new PdmNotFoundException("项目不存在。");
                var quantity = item.Id == project.Id ? command.Quantity : item.Quantity;
                IReadOnlyList<string> serials;
                if (organizationChanged)
                {
                    await ReleaseProjectSerialsAsync(connection, transaction, item, oldOrganization, now, cancellationToken);
                    var values = await ReserveSerialNumbersAsync(connection, transaction, organization.Id, quantity, cancellationToken);
                    serials = values.Select(value => $"{organization.ProjectCompanyCode}{value:D7}").ToArray();
                }
                else
                {
                    serials = await ResizeProjectSerialsAsync(connection, transaction, item, organization, quantity, cancellationToken);
                }

                var code = item.Id == project.Id ? rootCode : $"{rootCode}{item.Code[project.Code.Length..]}";
                var storageProjectCode = item.Id == project.Id ? $"{rootCode}-0" : code;
                var itemEquipmentTypeCode = item.Id == project.Id ? equipmentTypeCode : item.EquipmentTypeCode ?? equipmentTypeCode;
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE project SET code=@Code,name=@Name,project_alias=@ProjectAlias,organization_id=@OrganizationId,
                        project_type_code=@ProjectTypeCode,equipment_type_code=@EquipmentTypeCode,customer_code=@CustomerCode,
                        customer_name=@CustomerName,customer_project_sequence=@CustomerSequence,device_model=@DeviceModel,
                        signed_date=@SignedDate,quantity=@Quantity,vault_location=@VaultLocation,release_location=@ReleaseLocation,
                        row_version=row_version+1,updated_at=@Now WHERE id=@ProjectId
                    """,
                    new
                    {
                        ProjectId = item.Id,
                        Code = code,
                        Name = item.Id == project.Id ? command.Name : item.Name,
                        ProjectAlias = item.Id == project.Id ? command.ProjectAlias : item.ProjectAlias,
                        OrganizationId = organization.Id,
                        ProjectTypeCode = projectTypeCode,
                        EquipmentTypeCode = itemEquipmentTypeCode,
                        CustomerCode = customer.Code,
                        CustomerName = customer.Name,
                        CustomerSequence = customerSequence,
                        DeviceModel = $"{organization.ModelCompanyCode}-{itemEquipmentTypeCode}-{customer.Code}-{customerSequence:D3}-{BuildModelSuffixFromCode(code)}",
                        SignedDate = command.SignedDate?.ToDateTime(TimeOnly.MinValue),
                        Quantity = quantity,
                        VaultLocation = StorageLocationPolicy.RebaseProjectStorageLocation(item.VaultLocation, project.Code, rootCode, storageProjectCode),
                        ReleaseLocation = StorageLocationPolicy.RebaseProjectStorageLocation(item.ReleaseLocation, project.Code, rootCode, storageProjectCode),
                        Now = now
                    }, transaction, cancellationToken: cancellationToken));
                await ReplaceProjectSerialsAsync(connection, transaction, item.Id, serials, cancellationToken);
            }

            var saved = await FindProjectAsync(connection, transaction, projectId, cancellationToken)
                ?? throw new PdmNotFoundException("项目不存在。");
            await transaction.CommitAsync(cancellationToken);
            return saved;
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("重新编号后的项目号、型号或序列号已被占用，请刷新后重试。");
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static async Task<IReadOnlyList<string>> ResizeProjectSerialsAsync(MySqlConnection connection, System.Data.Common.DbTransaction transaction,
        Project project, ProjectOrganizationRow organization, int quantity, CancellationToken cancellationToken)
    {
        if (quantity == project.SerialNumbers.Count) return project.SerialNumbers;
        if (quantity < project.SerialNumbers.Count)
        {
            var removed = project.SerialNumbers.Skip(quantity).ToArray();
            await ReleaseSerialValuesAsync(connection, transaction, organization.Id, organization.ProjectCompanyCode, removed, DateTime.UtcNow, cancellationToken);
            return project.SerialNumbers.Take(quantity).ToArray();
        }
        var reserved = await ReserveSerialNumbersAsync(connection, transaction, organization.Id, quantity - project.SerialNumbers.Count, cancellationToken);
        return project.SerialNumbers.Concat(reserved.Select(value => $"{organization.ProjectCompanyCode}{value:D7}")).ToArray();
    }

    private static Task ReleaseProjectSerialsAsync(MySqlConnection connection, System.Data.Common.DbTransaction transaction, Project project,
        ProjectOrganizationRow organization, DateTime now, CancellationToken cancellationToken) =>
        ReleaseSerialValuesAsync(connection, transaction, organization.Id, organization.ProjectCompanyCode, project.SerialNumbers, now, cancellationToken);

    private static async Task ReleaseSerialValuesAsync(MySqlConnection connection, System.Data.Common.DbTransaction transaction, Guid organizationId,
        string projectCompanyCode, IReadOnlyList<string> serialNumbers, DateTime now, CancellationToken cancellationToken)
    {
        var values = serialNumbers
            .Select(serial => TryParseSerialSequence(serial, projectCompanyCode, out var value) ? value : (int?)null)
            .Where(value => value is not null)
            .Select(value => value!.Value)
            .Distinct()
            .ToArray();
        if (values.Length == 0) return;
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT IGNORE INTO released_serial_number(organization_id,sequence_value,released_at) VALUES(@OrganizationId,@Sequence,@Now)",
            values.Select(value => new { OrganizationId = organizationId, Sequence = value, Now = now }), transaction, cancellationToken: cancellationToken));
    }

    private static async Task ReplaceProjectSerialsAsync(MySqlConnection connection, System.Data.Common.DbTransaction transaction, Guid projectId,
        IReadOnlyList<string> serialNumbers, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM project_serial_number WHERE project_id=@ProjectId",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_serial_number(project_id,sequence_no,serial_number) VALUES(@ProjectId,@Sequence,@SerialNumber)",
            serialNumbers.Select((serial, index) => new { ProjectId = projectId, Sequence = index + 1, SerialNumber = serial }), transaction, cancellationToken: cancellationToken));
    }

    public async Task<Project> SetProjectExecutionUnitAsync(Guid projectId, Guid executionUnitId, string actor, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await connection.QuerySingleOrDefaultAsync<dynamic>(new CommandDefinition(
            "SELECT execution_unit_id ExecutionUnitId FROM project WHERE id=@ProjectId AND parent_project_id IS NULL FOR UPDATE",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        if (current is null) throw new PdmNotFoundException("主项目不存在。");
        if ((Guid?)current.ExecutionUnitId == executionUnitId)
        {
            await transaction.CommitAsync(cancellationToken);
            return await FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("主项目不存在。");
        }
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE project SET execution_unit_id=@ExecutionUnitId,row_version=row_version+1,updated_at=@Now WHERE id=@ProjectId AND parent_project_id IS NULL",
            new { ProjectId = projectId, ExecutionUnitId = executionUnitId, Now = now }, transaction, cancellationToken: cancellationToken));
        if (affected == 0) throw new PdmNotFoundException("主项目不存在。");
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE assignment FROM project_assignment assignment INNER JOIN project item ON item.id=assignment.project_id WHERE item.id=@ProjectId OR item.root_project_id=@ProjectId",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("主项目不存在。");
    }

    public async Task<Project> ClaimMainProjectAsync(Guid projectId, Guid companyId, Guid executionUnitId, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var args = new { ProjectId = projectId, CompanyId = companyId, ExecutionUnitId = executionUnitId, Actor = actor, Now = timeProvider.GetUtcNow().UtcDateTime };
        // 和事业部分配、人员配置锁同一主项目，在锁内再次核对空缺，避免后到的认领覆盖先到者。
        var eligible = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT 1 FROM project p
            JOIN organization_unit u ON u.id=p.execution_unit_id AND u.organization_id=p.organization_id
                AND u.kind='BusinessDivision' AND u.is_active=1
            JOIN pdm_user account ON account.username=@Actor AND account.company_id=p.organization_id AND account.is_active=1
            WHERE p.id=@ProjectId AND p.parent_project_id IS NULL AND p.is_active=1
                AND p.organization_id=@CompanyId AND p.execution_unit_id=@ExecutionUnitId FOR UPDATE
            """, args, transaction, cancellationToken: cancellationToken));
        if (eligible != 1) throw new PdmConflictException("项目、执行事业部或账号状态已变化，请刷新后重试。");
        var occupied = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT 1 FROM project_assignment WHERE project_id=@ProjectId AND assignment_type='PrimaryProjectManager' LIMIT 1 FOR UPDATE",
            args, transaction, cancellationToken: cancellationToken));
        if (occupied == 1) throw new PdmConflictException("该项目已有项目经理，请刷新后查看。");
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM project_assignment WHERE project_id=@ProjectId AND username=@Actor AND assignment_type='CollaborativeProjectManager';
            INSERT INTO project_assignment(project_id,username,assignment_type,assigned_by,assigned_at)
                VALUES(@ProjectId,@Actor,'PrimaryProjectManager',@Actor,@Now);
            """, args, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("主项目不存在。");
    }

    public async Task<Project> SetMainProjectStaffingAsync(Guid projectId, SetMainProjectStaffingCommand command, string actor, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM project WHERE id=@ProjectId AND parent_project_id IS NULL FOR UPDATE", new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        if (exists == 0) throw new PdmNotFoundException("主项目不存在。");
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM project_assignment WHERE project_id=@ProjectId AND assignment_type IN ('PrimaryProjectManager','CollaborativeProjectManager','DesignLead')",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        var assignments = new[]
        {
            new { Username = command.PrimaryProjectManager, Type = ProjectAssignmentType.PrimaryProjectManager.ToString() }
        }
            .Concat(command.CollaborativeProjectManagers.Select(username => new { Username = username, Type = ProjectAssignmentType.CollaborativeProjectManager.ToString() }))
            .Concat(command.DesignLeads.Select(username => new { Username = username, Type = ProjectAssignmentType.DesignLead.ToString() }));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_assignment(project_id,username,assignment_type,assigned_by,assigned_at) VALUES(@ProjectId,@Username,@Type,@Actor,@Now)",
            assignments.Select(item => new { ProjectId = projectId, item.Username, item.Type, Actor = actor, Now = now }), transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("主项目不存在。");
    }

    public async Task<Project> SetChildProjectDesignersAsync(Guid projectId, IReadOnlyList<string> designers, string actor, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM project WHERE id=@ProjectId FOR UPDATE", new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        if (exists == 0) throw new PdmNotFoundException("项目不存在。");
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM project_assignment WHERE project_id=@ProjectId AND assignment_type='Designer'", new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_assignment(project_id,username,assignment_type,assigned_by,assigned_at) VALUES(@ProjectId,@Username,'Designer',@Actor,@Now)",
            designers.Select(username => new { ProjectId = projectId, Username = username, Actor = actor, Now = now }), transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目不存在。");
    }

    public async Task<Project> SetProjectPhaseOwnersAsync(Guid projectId, IReadOnlyDictionary<string, string> phaseOwners, string actor, CancellationToken cancellationToken, IReadOnlyCollection<string>? selectedPhases = null)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM project WHERE id=@ProjectId FOR UPDATE", new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        if (exists == 0) throw new PdmNotFoundException("项目不存在。");
        await connection.ExecuteAsync(new CommandDefinition(
            selectedPhases is null
                ? "DELETE FROM project_assignment WHERE project_id=@ProjectId AND assignment_type LIKE 'PhaseOwner:%'"
                : "DELETE FROM project_assignment WHERE project_id=@ProjectId AND assignment_type IN @Types",
            new { ProjectId = projectId, Types = selectedPhases?.Select(phase => $"PhaseOwner:{phase}").ToArray() },
            transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_assignment(project_id,username,assignment_type,assigned_by,assigned_at) VALUES(@ProjectId,@Username,@Type,@Actor,@Now)",
            phaseOwners.SelectMany(item => item.Value.Split('、', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(username => new { ProjectId = projectId, Username = username, Type = $"PhaseOwner:{item.Key}", Actor = actor, Now = now })), transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目不存在。");
    }

    public async Task<Project> SetChildProjectManagerAsync(Guid projectId, string projectManager, string actor, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM project WHERE id=@ProjectId AND parent_project_id IS NOT NULL FOR UPDATE", new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        if (exists == 0) throw new PdmNotFoundException("子项目不存在。");
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM project_assignment WHERE project_id=@ProjectId AND assignment_type='PrimaryProjectManager'", new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_assignment(project_id,username,assignment_type,assigned_by,assigned_at) VALUES(@ProjectId,@Username,'PrimaryProjectManager',@Actor,@Now)",
            new { ProjectId = projectId, Username = projectManager, Actor = actor, Now = now }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("子项目不存在。");
    }

    private static ProjectOrganization MapOrganization(ProjectOrganizationRow row) => new(
        row.Id, row.Name, row.ProjectCompanyCode, row.ModelCompanyCode, row.CrmCompanyName, row.IsActive,
        checked((int)row.CurrentProjectSequence), checked((int)row.CurrentSerialSequence));

    private static OrganizationUnit MapOrganizationUnit(OrganizationUnitRow row) => new(
        row.Id, row.OrganizationId, row.ParentUnitId, row.Code, row.Name, Enum.Parse<OrganizationUnitKind>(row.Kind), row.IsActive, row.SortOrder, row.CanManufacture, row.CanArchiveStandardLibrary);

    private sealed class OrganizationUnitRow
    {
        public Guid Id { get; init; }
        public Guid OrganizationId { get; init; }
        public Guid? ParentUnitId { get; init; }
        public string Code { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
        public bool IsActive { get; init; }
        public int SortOrder { get; init; }
        public bool CanManufacture { get; init; }
        public bool CanArchiveStandardLibrary { get; init; }
    }

    private sealed class OrganizationMembershipRow
    {
        public Guid UnitId { get; init; }
        public string Username { get; init; } = string.Empty;
        public bool IsPrimary { get; init; }
    }

    private sealed class OrganizationManagerRow
    {
        public Guid UnitId { get; init; }
        public string Username { get; init; } = string.Empty;
        public bool IsPrimary { get; init; }
    }
}
