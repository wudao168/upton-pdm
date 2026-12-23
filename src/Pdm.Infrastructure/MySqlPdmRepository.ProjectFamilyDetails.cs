using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    public async Task<Project> UpdateProjectFamilyDetailsAsync(ProjectFamilyDetailsEdit edit, string actor, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        CommandDefinition Query(string sql, object parameters) => new(sql, parameters, transaction, cancellationToken: ct);
        var parentId = edit.Parent.Id;
        try
        {
            const string columns = "SELECT id,code,name,project_alias,quantity,signed_date,parent_project_id,root_project_id,organization_id,project_type_code,equipment_type_code,owner,vault_location,release_location,is_active FROM project ";
            var parentRow = await connection.QuerySingleOrDefaultAsync<ProjectRow>(
                Query(columns + "WHERE id=@Id FOR UPDATE", new { Id = parentId }))
                ?? throw new PdmNotFoundException("主项目不存在。");
            var rows = edit.Children.Count == 0 ? [] : await connection.QueryAsync<ProjectRow>(
                Query(columns + "WHERE parent_project_id=@Id AND id IN @Ids ORDER BY child_sequence,id FOR UPDATE",
                    new { Id = parentId, Ids = edit.Children.Select(child => child.ProjectId).ToArray() }));
            var parent = MapProject(parentRow);
            var changes = ProjectFamilyDetailsRules.Plan(parent, rows.Select(row => MapProject(row)).ToDictionary(child => child.Id), edit);
            var creation = edit.ChildCreation;
            var sequences = creation is null ? [] : ProjectChildCreation.ConfirmSequences(edit.Parent,
                await connection.QueryAsync<int>(Query(UsedSubprojectSequencesSql + " FOR UPDATE", new { ParentProjectId = parentId })),
                creation.PreviewCodes);
            async Task<ProjectOrganizationRow> ReadOrganizationAsync() =>
                await connection.QuerySingleOrDefaultAsync<ProjectOrganizationRow>(Query(
                    "SELECT id,name,project_company_code,model_company_code,crm_company_name,is_active FROM project_organization WHERE id=@Id FOR UPDATE",
                    new { Id = parent.OrganizationId })) ?? throw new PdmRuleException("项目缺少所属公司，不能分配设备序列号。");
            ProjectOrganizationRow? organization = null;
            var quantities = changes.Where(change => change.QuantityChanged).ToArray();
            if (quantities.Length > 0)
            {
                var quantityIds = quantities.Select(change => change.Original.Id).ToArray();
                var reducedIds = quantities.Where(change => change.QuantityReduced).Select(change => change.Original.Id).ToArray();
                if (quantityIds.Contains(parentId))
                {
                    // 发布包通过项目外键写入，锁定整个主项目范围后再校验是否允许变更主项目数量。
                    await connection.QueryAsync<Guid>(Query(
                        "SELECT id FROM project WHERE root_project_id=@Id AND id<>@Id ORDER BY id FOR UPDATE", new { Id = parentId }));
                }
                var withRelease = (await connection.QueryAsync<Guid>(Query(
                    "SELECT DISTINCT project_id FROM release_package WHERE project_id IN @Ids", new { Ids = quantityIds }))).ToHashSet();
                if (quantityIds.Contains(parentId) && await connection.ExecuteScalarAsync<bool>(Query(
                    "SELECT EXISTS(SELECT 1 FROM project p JOIN release_package r ON r.project_id=p.id WHERE p.root_project_id=@Id)",
                    new { Id = parentId }))) withRelease.Add(parentId);
                var withDocuments = reducedIds.Length == 0 ? new HashSet<Guid>() : (await connection.QueryAsync<(Guid ProjectId, bool Active)>(Query(
                    "SELECT project_id,deleted_at IS NULL AND purged_at IS NULL FROM document WHERE project_id IN @Ids FOR UPDATE",
                    new { Ids = reducedIds }))).Where(document => document.Active).Select(document => document.ProjectId).ToHashSet();
                foreach (var change in quantities)
                    ProjectFamilyDetailsRules.RequireQuantityEditable(change, withRelease.Contains(change.Original.Id), withDocuments.Contains(change.Original.Id));

                organization = await ReadOrganizationAsync();
                var serials = (await connection.QueryAsync<(Guid ProjectId, string Serial)>(Query(
                    "SELECT project_id,serial_number FROM project_serial_number WHERE project_id IN @Ids ORDER BY project_id,sequence_no",
                    new { Ids = quantityIds }))).ToLookup(serial => serial.ProjectId, serial => serial.Serial);
                foreach (var change in quantities)
                {
                    var original = change.Original with { SerialNumbers = serials[change.Original.Id].ToArray() };
                    var updated = await ResizeProjectSerialsAsync(connection, transaction, original, organization, change.Quantity, ct);
                    await ReplaceProjectSerialsAsync(connection, transaction, original.Id, updated, ct);
                }
            }

            foreach (var change in changes)
            {
                await connection.ExecuteAsync(Query(
                    "UPDATE project SET name=@Name,project_alias=@ProjectAlias,quantity=@Quantity,signed_date=@SignedDate,row_version=row_version+1,updated_at=@Now WHERE id=@Id",
                    new { change.Name, change.ProjectAlias, change.Quantity, SignedDate = change.SignedDate?.ToDateTime(TimeOnly.MinValue), Now = now.UtcDateTime, change.Original.Id }));
                await InsertAuditAsync(connection, transaction, AuditParameters(ProjectFamilyDetailsRules.Audit(change, actor, now)), ct);
            }
            if (parent.SignedDate != edit.Details.SignedDate)
                await connection.ExecuteAsync(Query(
                    "UPDATE project SET signed_date=@SignedDate,row_version=row_version+1,updated_at=@Now WHERE root_project_id=@Id AND NOT (signed_date <=> @SignedDate)",
                    new { SignedDate = edit.Details.SignedDate?.ToDateTime(TimeOnly.MinValue), Now = now.UtcDateTime, Id = parentId }));
            var saved = await FindProjectAsync(connection, transaction, parentId, ct)
                ?? throw new PdmNotFoundException("主项目不存在。");
            if (creation is not null)
            {
                ProjectChildCreation.RequireParentNumberingData(saved);
                organization ??= await ReadOrganizationAsync();
                await InsertSubprojectsAsync(connection, transaction, saved with { RootProjectId = parentId },
                    saved.Code, organization, creation.Command, sequences, actor, now, ct);
                await EnsureProjectFolderTreeAsync(connection, transaction, parentId, ct);
            }
            await transaction.CommitAsync(ct);
            return saved;
        }
        catch (MySqlException exception) when (exception.Number is 1062 or 1205 or 1213)
        {
            throw new PdmConflictException("项目或设备序列号正在被其他操作使用，请刷新后重试。");
        }
    }
}
