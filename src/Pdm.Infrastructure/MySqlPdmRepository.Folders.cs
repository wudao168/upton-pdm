using System.Data;
using System.Data.Common;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    public async Task EnsureProjectFolderTreeAsync(Guid projectId, CancellationToken cancellationToken)
    {
        if (await ProjectFolderTreeIsCurrentAsync(projectId, cancellationToken)) return;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await EnsureProjectFolderTreeOnceAsync(projectId, cancellationToken);
                return;
            }
            catch (MySqlException exception) when (attempt < 2 && exception.Number is 1205 or 1213)
            {
                // The failed transaction is disposed/rolled back before retrying the whole directory operation.
                await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), cancellationToken);
            }
        }
    }

    private async Task EnsureProjectFolderTreeOnceAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var project = await connection.QuerySingleOrDefaultAsync<FolderProjectRow>(new CommandDefinition(
            "SELECT id,code,parent_project_id,root_project_id,child_sequence FROM project WHERE id=@ProjectId",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("项目不存在。");
        var rootId = project.RootProjectId ?? project.Id;
        await EnsureProjectFolderTreeAsync(connection, transaction, rootId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task EnsureProjectFolderTreeAsync(MySqlConnection connection, DbTransaction transaction, Guid rootId, CancellationToken cancellationToken)
    {
        // Serialize initialization within one project tree without locking unrelated project folders.
        var root = await connection.QuerySingleAsync<FolderProjectRow>(new CommandDefinition(
            "SELECT id,code,parent_project_id,root_project_id,child_sequence FROM project WHERE id=@ProjectId FOR UPDATE",
            new { ProjectId = rootId }, transaction, cancellationToken: cancellationToken));
        var projects = (await connection.QueryAsync<FolderProjectRow>(new CommandDefinition(
            "SELECT id,code,parent_project_id,root_project_id,child_sequence FROM project WHERE id=@RootId OR root_project_id=@RootId ORDER BY code",
            new { RootId = rootId }, transaction, cancellationToken: cancellationToken))).ToArray();
        var template = (await connection.QueryAsync<FolderTemplateRow>(new CommandDefinition(
            "SELECT folder_key,parent_key,name,purpose,sort_order,is_system,inherit_permissions FROM folder_template_node ORDER BY sort_order,folder_key",
            transaction: transaction, cancellationToken: cancellationToken))).ToArray();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var existingFolders = (await connection.QueryAsync<ProjectFolderRow>(new CommandDefinition(
            "SELECT id,root_project_id,parent_folder_id,target_project_id,folder_key,template_key,name,purpose,sort_order,is_system,inherit_permissions FROM project_folder WHERE root_project_id=@RootId",
            new { RootId = rootId }, transaction, cancellationToken: cancellationToken)))
            .ToDictionary(item => item.FolderKey, StringComparer.OrdinalIgnoreCase);

        var actualIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var rootFolderId = await UpsertFolderAsync(connection, transaction, existingFolders, rootId, null, root.Id, "root", "root", root.Code,
            ProjectFolderPurpose.Root, 0, true, true, now, cancellationToken);
        actualIds["root"] = rootFolderId;

        var pending = template.Where(item => item.Purpose != ProjectFolderPurpose.ProjectContainer).ToList();
        while (pending.Count > 0)
        {
            var ready = pending.Where(item => string.IsNullOrWhiteSpace(item.ParentKey) || actualIds.ContainsKey(item.ParentKey)).ToArray();
            if (ready.Length == 0) throw new PdmRuleException("目录模板存在无效的父子关系。");
            foreach (var node in ready)
            {
                var parentId = string.IsNullOrWhiteSpace(node.ParentKey) ? rootFolderId : actualIds[node.ParentKey];
                actualIds[node.FolderKey] = await UpsertFolderAsync(connection, transaction, existingFolders, rootId, parentId, null,
                    node.FolderKey, node.FolderKey, node.Name, node.Purpose, node.SortOrder, node.IsSystem,
                    node.InheritPermissions, now, cancellationToken);
                pending.Remove(node);
            }
        }

        foreach (var templateKey in new[] { "mechanical.project", "electrical.project" })
        {
            var node = template.Single(item => string.Equals(item.FolderKey, templateKey, StringComparison.OrdinalIgnoreCase));
            var parentId = actualIds[node.ParentKey!];
            foreach (var target in projects)
            {
                var isRoot = target.Id == root.Id;
                var folderName = isRoot ? $"{root.Code}-0" : target.Code;
                var folderKey = $"{templateKey}:{target.Id:N}";
                await UpsertFolderAsync(connection, transaction, existingFolders, rootId, parentId, target.Id, folderKey, templateKey,
                    folderName, ProjectFolderPurpose.ProjectContainer, 10 + (target.ChildSequence ?? 0), true,
                    node.InheritPermissions, now, cancellationToken);
            }
        }

        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE document d
            INNER JOIN project p ON p.id=d.project_id
            INNER JOIN project_folder f ON f.root_project_id=COALESCE(p.root_project_id,p.id)
                AND f.target_project_id=d.project_id AND f.template_key='mechanical.project'
            SET d.folder_id=f.id
            WHERE d.folder_id IS NULL AND f.root_project_id=@RootId
            """,
            new { RootId = rootId }, transaction, cancellationToken: cancellationToken));
    }

    public Task<IReadOnlyList<ProjectFolder>> ListProjectFoldersAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken) =>
        ReadProjectFoldersAsync(projectId, actor, role, cancellationToken);

    public Task<IReadOnlyList<ProjectFolder>> ListProjectGalleryFoldersAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken) =>
        ReadProjectFoldersAsync(projectId, actor, role, cancellationToken, galleryOnly: true);

    private async Task<IReadOnlyList<ProjectFolder>> ReadProjectFoldersAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken,
        Guid? documentFolderId = null, bool defaultDocumentFolderOnly = false, bool galleryOnly = false)
    {
        await EnsureProjectFolderTreeAsync(projectId, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var rootId = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT COALESCE(root_project_id,id) FROM project WHERE id=@ProjectId",
            new { ProjectId = projectId }, cancellationToken: cancellationToken));
        var rows = (await connection.QueryAsync<ProjectFolderRow>(new CommandDefinition(
            "SELECT id,root_project_id,parent_folder_id,target_project_id,folder_key,template_key,name,purpose,sort_order,is_system,inherit_permissions FROM project_folder WHERE root_project_id=@RootId ORDER BY sort_order,name",
            new { RootId = rootId }, cancellationToken: cancellationToken))).ToArray();
        var byId = rows.ToDictionary(item => item.Id);
        var selectedRows = galleryOnly ? ProjectGalleryRows(rows)
            : rows.Where(row => documentFolderId.HasValue ? row.Id == documentFolderId.Value
                : !defaultDocumentFolderOnly || row.TargetProjectId == projectId && row.TemplateKey == "mechanical.project").ToArray();
        var folderIds = galleryOnly ? ProjectGalleryPermissionFolders(selectedRows, byId) : rows.Select(item => item.Id).ToArray();
        var permissionRows = folderIds.Length == 0
            ? []
            : (await connection.QueryAsync<FolderPermissionRow>(new CommandDefinition(
                "SELECT id,folder_id,principal_type,principal_key,access_mask FROM project_folder_permission WHERE folder_id IN @FolderIds",
                new { FolderIds = folderIds }, cancellationToken: cancellationToken))).ToArray();
        var templatePermissionRows = (await connection.QueryAsync<TemplatePermissionRow>(new CommandDefinition(
            "SELECT id,folder_key,principal_type,principal_key,access_mask FROM folder_template_permission",
            cancellationToken: cancellationToken))).ToArray();
        var roleCodes = string.Equals(TenantContext.Current?.Username, actor, StringComparison.OrdinalIgnoreCase)
            ? TenantContext.Current!.EffectiveRoleCodes
            : (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT assignment.role_code FROM pdm_user user_account INNER JOIN pdm_user_role assignment ON assignment.user_id=user_account.id WHERE user_account.username=@Actor ORDER BY assignment.is_primary DESC,assignment.created_at,assignment.role_code",
                new { Actor = actor }, cancellationToken: cancellationToken))).DefaultIfEmpty(role.ToString()).ToArray();
        // Permission checks below open their own connections; release this read connection first.
        await connection.CloseAsync();
        var authorization = await GetAuthorizationSettingsAsync(cancellationToken);
        // 同一次读取共用项目授权快照，覆盖文件夹的可见性和模板默认权限。
        var grants = new Dictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot?>();
        var unresolved = new List<Guid>();
        foreach (var target in selectedRows.Select(row => row.TargetProjectId ?? projectId).Distinct())
        {
            if (AuthorizationPolicy.TryGetRequestProjectGrant(target, actor, out var grant))
                grants.Add(target, grant);
            else
                unresolved.Add(target);
        }
        if (unresolved.Count > 0)
        {
            var resources = await FindProjectsAsync(unresolved, cancellationToken);
            var batch = await AuthorizationPolicy.ReadProjectGrantsAsync(this, unresolved, resources, actor, cancellationToken);
            foreach (var (target, grant) in batch) grants.Add(target, grant);
        }

        var result = new List<ProjectFolder>(selectedRows.Length);
        foreach (var row in selectedRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var explicitRules = permissionRows.Where(item => item.FolderId == row.Id).Select(MapRule).ToArray();
            var grant = grants.GetValueOrDefault(row.TargetProjectId ?? projectId);
            var defaultAccess = grant is null ? FolderAccess.None
                : AuthorizationPolicy.FolderDefaults(authorization, grant.Resource with { FolderTemplate = row.TemplateKey });
            var access = row.TargetProjectId is null || grant?.Allows(PermissionCodes.ProjectView) == true
                ? ResolveAccess(row, byId, permissionRows, templatePermissionRows, actor, roleCodes, defaultAccess)
                : FolderAccess.None;
            result.Add(MapFolder(row) with { EffectiveAccess = access, Permissions = explicitRules });
        }
        return result;
    }

    private static ProjectFolderRow[] ProjectGalleryRows(ProjectFolderRow[] rows)
    {
        var root = rows.FirstOrDefault(row => row.IsSystem && row.FolderKey == ProjectGalleryMedia.FolderKey);
        if (root is null) return [];
        var children = rows.ToLookup(row => row.ParentFolderId);
        var found = new List<ProjectFolderRow> { root };
        var seen = new HashSet<Guid> { root.Id };
        for (var index = 0; index < found.Count; index++)
            foreach (var child in children[found[index].Id])
                if (seen.Add(child.Id)) found.Add(child);
        return found.ToArray();
    }

    private static Guid[] ProjectGalleryPermissionFolders(ProjectFolderRow[] rows, IReadOnlyDictionary<Guid, ProjectFolderRow> byId)
    {
        var ids = rows.Select(row => row.Id).ToHashSet();
        if (rows.Length > 0)
            for (var next = rows[0].ParentFolderId; next is Guid id && ids.Add(id); next = byId.GetValueOrDefault(id)?.ParentFolderId) { }
        return ids.ToArray();
    }

    public async Task<IReadOnlyList<ProjectFolderTemplateNode>> ListFolderTemplateAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = (await connection.QueryAsync<FolderTemplateRow>(new CommandDefinition(
            "SELECT folder_key,parent_key,name,purpose,sort_order,is_system,inherit_permissions FROM folder_template_node ORDER BY COALESCE(parent_key,''),sort_order,folder_key",
            cancellationToken: cancellationToken))).ToArray();
        var permissions = (await connection.QueryAsync<TemplatePermissionRow>(new CommandDefinition(
            "SELECT id,folder_key,principal_type,principal_key,access_mask FROM folder_template_permission",
            cancellationToken: cancellationToken))).ToArray();
        return rows.Select(row => new ProjectFolderTemplateNode(row.FolderKey, row.ParentKey, row.Name, row.Purpose, row.SortOrder, row.IsSystem, row.InheritPermissions)
        {
            Permissions = permissions.Where(item => item.FolderKey == row.FolderKey).Select(item => MapRule(item.Id, item.PrincipalType, item.PrincipalKey, item.AccessMask)).ToArray()
        }).ToArray();
    }

    public async Task<IReadOnlyList<ProjectFolderTemplateNode>> SaveFolderTemplateAsync(IReadOnlyList<SaveFolderTemplateNodeCommand> nodes, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var existingKeys = (await connection.QueryAsync<string>(new CommandDefinition("SELECT folder_key FROM folder_template_node", transaction: transaction, cancellationToken: cancellationToken))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (nodes.Count != existingKeys.Count || nodes.Any(item => !existingKeys.Contains(item.FolderKey)))
            throw new PdmRuleException("目录模板节点必须完整，不能新增或删除系统目录。");
        foreach (var node in nodes)
        {
            var name = node.Name.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 160) throw new PdmRuleException("目录名称不能为空且不能超过160个字符。");
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE folder_template_node SET name=@Name,sort_order=@SortOrder,inherit_permissions=@Inherit WHERE folder_key=@FolderKey",
                new { node.FolderKey, Name = name, node.SortOrder, Inherit = node.InheritPermissions }, transaction, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM folder_template_permission WHERE folder_key=@FolderKey", new { node.FolderKey }, transaction, cancellationToken: cancellationToken));
            await InsertTemplatePermissionsAsync(connection, transaction, node.FolderKey, node.Permissions, cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE project_folder f
                SET f.inherit_permissions=@Inherit, f.updated_at=@Now
                WHERE f.template_key=@FolderKey
                  AND f.inherit_permissions<>@Inherit
                  AND NOT EXISTS(SELECT 1 FROM project_folder_permission p WHERE p.folder_id=f.id)
                """,
                new { node.FolderKey, Inherit = node.InheritPermissions, Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));
        }
        await transaction.CommitAsync(cancellationToken);
        return await ListFolderTemplateAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ProjectFolder>> SetProjectFolderPermissionsAsync(Guid projectId, Guid folderId, IReadOnlyList<SaveFolderPermissionCommand> permissions, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await EnsureProjectFolderTreeAsync(projectId, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var belongs = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT 1 FROM project_folder f INNER JOIN project p ON p.id=@ProjectId WHERE f.id=@FolderId AND f.root_project_id=COALESCE(p.root_project_id,p.id)",
            new { ProjectId = projectId, FolderId = folderId }, transaction, cancellationToken: cancellationToken));
        if (belongs != 1) throw new PdmNotFoundException("项目目录不存在。");
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM project_folder_permission WHERE folder_id=@FolderId", new { FolderId = folderId }, transaction, cancellationToken: cancellationToken));
        await InsertProjectPermissionsAsync(connection, transaction, folderId, permissions, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ListProjectFoldersAsync(projectId, actor, role, cancellationToken);
    }

    public async Task<ProjectFolder> CreateProjectFolderAsync(Guid projectId, Guid parentFolderId, string name, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var parent = await connection.QuerySingleOrDefaultAsync<ProjectFolderRow>(new CommandDefinition(
            "SELECT f.id,f.root_project_id,f.parent_folder_id,f.target_project_id,f.folder_key,f.template_key,f.name,f.purpose,f.sort_order,f.is_system,f.inherit_permissions FROM project_folder f INNER JOIN project p ON p.id=@ProjectId WHERE f.id=@ParentFolderId AND f.root_project_id=COALESCE(p.root_project_id,p.id) AND f.purpose='Standard'",
            new { ProjectId = projectId, ParentFolderId = parentFolderId }, cancellationToken: cancellationToken)) ?? throw new PdmNotFoundException("目标业务目录不存在。");
        var duplicate = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT EXISTS(SELECT 1 FROM project_folder WHERE parent_folder_id=@ParentFolderId AND LOWER(name)=LOWER(@Name))", new { ParentFolderId = parentFolderId, Name = name }, cancellationToken: cancellationToken));
        if (duplicate == 1) throw new PdmConflictException("该目录下已存在同名文件夹。");
        var id = Guid.NewGuid();
        var sortOrder = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COALESCE(MAX(sort_order),0)+10 FROM project_folder WHERE parent_folder_id=@ParentFolderId", new { ParentFolderId = parentFolderId }, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_folder(id,root_project_id,parent_folder_id,target_project_id,folder_key,template_key,name,purpose,sort_order,is_system,inherit_permissions,created_at,updated_at) VALUES(@Id,@RootProjectId,@ParentFolderId,NULL,@FolderKey,'custom',@Name,'Standard',@SortOrder,0,1,@Now,@Now)",
            new { Id = id, parent.RootProjectId, ParentFolderId = parentFolderId, FolderKey = $"custom:{id:N}", Name = name, SortOrder = sortOrder, Now = timeProvider.GetUtcNow().UtcDateTime }, cancellationToken: cancellationToken));
        return new(id, parent.RootProjectId, parentFolderId, null, $"custom:{id:N}", "custom", name, ProjectFolderPurpose.Standard, sortOrder, false, true);
    }

    public async Task<ProjectFolder> RenameProjectFolderAsync(Guid projectId, Guid folderId, string name, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        try
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE project_folder f INNER JOIN project p ON p.id=@ProjectId SET f.name=@Name,f.updated_at=@Now WHERE f.id=@FolderId AND f.root_project_id=COALESCE(p.root_project_id,p.id) AND f.is_system=0 AND f.purpose='Standard'",
                new { ProjectId = projectId, FolderId = folderId, Name = name, Now = timeProvider.GetUtcNow().UtcDateTime }, cancellationToken: cancellationToken));
            if (affected == 0) throw new PdmNotFoundException("自定义文件夹不存在。");
        }
        catch (MySqlConnector.MySqlException exception) when (exception.Number == 1062) { throw new PdmConflictException("该目录下已存在同名文件夹。"); }
        return await FindProjectFolderAsync(connection, folderId, cancellationToken);
    }

    public async Task<ProjectFolder> MoveProjectFolderAsync(Guid projectId, Guid folderId, Guid parentFolderId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = (await connection.QueryAsync<ProjectFolderRow>(new CommandDefinition(
            "SELECT f.id,f.root_project_id,f.parent_folder_id,f.target_project_id,f.folder_key,f.template_key,f.name,f.purpose,f.sort_order,f.is_system,f.inherit_permissions FROM project_folder f INNER JOIN project p ON p.id=@ProjectId WHERE f.root_project_id=COALESCE(p.root_project_id,p.id)",
            new { ProjectId = projectId }, cancellationToken: cancellationToken))).ToArray();
        var folder = rows.SingleOrDefault(item => item.Id == folderId && !item.IsSystem && item.Purpose == ProjectFolderPurpose.Standard) ?? throw new PdmNotFoundException("自定义文件夹不存在。");
        var parent = rows.SingleOrDefault(item => item.Id == parentFolderId && item.Purpose == ProjectFolderPurpose.Standard) ?? throw new PdmNotFoundException("目标业务目录不存在。");
        for (var current = parent; current is not null; current = current.ParentFolderId is Guid id ? rows.SingleOrDefault(item => item.Id == id) : null)
            if (current.Id == folder.Id) throw new PdmRuleException("文件夹不能移动到自身或其子目录。");
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("UPDATE project_folder SET parent_folder_id=@ParentFolderId,updated_at=@Now WHERE id=@FolderId", new { FolderId = folderId, ParentFolderId = parentFolderId, Now = timeProvider.GetUtcNow().UtcDateTime }, cancellationToken: cancellationToken));
        }
        catch (MySqlConnector.MySqlException exception) when (exception.Number == 1062) { throw new PdmConflictException("目标目录下已存在同名文件夹。"); }
        return await FindProjectFolderAsync(connection, folderId, cancellationToken);
    }

    public async Task DeleteProjectFolderAsync(Guid projectId, Guid folderId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        try
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition("""
                DELETE f FROM project_folder f
                INNER JOIN project p ON p.id=@ProjectId AND f.root_project_id=COALESCE(p.root_project_id,p.id)
                LEFT JOIN project_folder child ON child.parent_folder_id=f.id
                WHERE f.id=@FolderId AND f.is_system=0 AND f.purpose='Standard' AND child.id IS NULL
                """, new { ProjectId = projectId, FolderId = folderId }, cancellationToken: cancellationToken));
            if (affected == 0) throw new PdmConflictException("只能删除空的自定义文件夹。");
        }
        catch (MySqlConnector.MySqlException exception) when (exception.Number == 1451)
        {
            throw new PdmConflictException("文件夹仍有文件或回收站记录，请先核对目录内容后再删除。");
        }
    }

    private static async Task<ProjectFolder> FindProjectFolderAsync(DbConnection connection, Guid folderId, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<ProjectFolderRow>(new CommandDefinition("SELECT id,root_project_id,parent_folder_id,target_project_id,folder_key,template_key,name,purpose,sort_order,is_system,inherit_permissions FROM project_folder WHERE id=@FolderId", new { FolderId = folderId }, cancellationToken: cancellationToken)) ?? throw new PdmNotFoundException("项目文件夹不存在。");
        return MapFolder(row);
    }

    private static async Task<Guid> UpsertFolderAsync(DbConnection connection, DbTransaction transaction,
        IReadOnlyDictionary<string, ProjectFolderRow> existingFolders, Guid rootProjectId, Guid? parentFolderId,
        Guid? targetProjectId, string folderKey, string templateKey, string name, ProjectFolderPurpose purpose, int sortOrder,
        bool isSystem, bool inheritPermissions, DateTime now, CancellationToken cancellationToken)
    {
        existingFolders.TryGetValue(folderKey, out var existing);
        if (existing is not null && existing.ParentFolderId == parentFolderId && existing.TargetProjectId == targetProjectId
            && existing.TemplateKey == templateKey && existing.Name == name && existing.Purpose == purpose
            && existing.SortOrder == sortOrder && existing.IsSystem == isSystem && existing.InheritPermissions == inheritPermissions)
            return existing.Id;

        var id = existing?.Id ?? Guid.NewGuid();
        await connection.ExecuteAsync(new CommandDefinition(
            existing is null ? """
            INSERT INTO project_folder(id,root_project_id,parent_folder_id,target_project_id,folder_key,template_key,name,purpose,sort_order,is_system,inherit_permissions,created_at,updated_at)
            VALUES(@Id,@RootProjectId,@ParentFolderId,@TargetProjectId,@FolderKey,@TemplateKey,@Name,@Purpose,@SortOrder,@IsSystem,@InheritPermissions,@Now,@Now)
            """ : """
            UPDATE project_folder SET parent_folder_id=@ParentFolderId,target_project_id=@TargetProjectId,
                template_key=@TemplateKey,name=@Name,purpose=@Purpose,sort_order=@SortOrder,
                is_system=@IsSystem,inherit_permissions=@InheritPermissions,updated_at=@Now
            WHERE id=@Id
            """,
            new { Id = id, RootProjectId = rootProjectId, ParentFolderId = parentFolderId, TargetProjectId = targetProjectId, FolderKey = folderKey,
                TemplateKey = templateKey, Name = name, Purpose = purpose.ToString(), SortOrder = sortOrder, IsSystem = isSystem,
                InheritPermissions = inheritPermissions, Now = now }, transaction, cancellationToken: cancellationToken));
        return id;
    }

    private static async Task<Guid> ResolveDocumentFolderAsync(DbConnection connection, DbTransaction transaction, Guid projectId, Guid? requestedFolderId, CancellationToken cancellationToken)
    {
        var folderId = requestedFolderId is null
            ? await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT id FROM project_folder WHERE target_project_id=@ProjectId AND template_key='mechanical.project' LIMIT 1",
                new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken))
            : await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT id FROM project_folder WHERE id=@FolderId AND target_project_id=@ProjectId AND purpose='ProjectContainer'",
                new { FolderId = requestedFolderId.Value, ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        return folderId ?? throw new PdmRuleException("图档只能登记到机械图纸或电气图纸下当前项目对应的目录。");
    }

    private static FolderAccess ResolveAccess(ProjectFolderRow row, IReadOnlyDictionary<Guid, ProjectFolderRow> byId,
        IReadOnlyList<FolderPermissionRow> explicitRules, IReadOnlyList<TemplatePermissionRow> templateRules,
        string actor, IReadOnlyList<string> roleCodes, FolderAccess defaultAccess)
    {
        if (defaultAccess == FolderAccess.All) return defaultAccess;
        ProjectFolderRow? current = row;
        while (current is not null)
        {
            var matches = explicitRules.Where(item => item.FolderId == current.Id && Matches(item.PrincipalType, item.PrincipalKey, actor, roleCodes)).ToArray();
            if (matches.Length == 0)
                matches = templateRules.Where(item => item.FolderKey == current.TemplateKey && Matches(item.PrincipalType, item.PrincipalKey, actor, roleCodes))
                    .Select(item => new FolderPermissionRow { Id = item.Id, FolderId = current.Id, PrincipalType = item.PrincipalType, PrincipalKey = item.PrincipalKey, AccessMask = item.AccessMask }).ToArray();
            if (matches.Length > 0) return matches.Aggregate(FolderAccess.None, (value, item) => value | (FolderAccess)item.AccessMask);

            if (!current.InheritPermissions || current.ParentFolderId is null) break;
            current = byId.GetValueOrDefault(current.ParentFolderId.Value);
        }
        return defaultAccess;
    }

    private static bool Matches(string type, string key, string actor, IReadOnlyList<string> roleCodes) =>
        (type == FolderPrincipalType.User.ToString() && string.Equals(key, actor, StringComparison.OrdinalIgnoreCase))
        || (type == FolderPrincipalType.Role.ToString() && roleCodes.Contains(key, StringComparer.OrdinalIgnoreCase));

    private static async Task InsertTemplatePermissionsAsync(DbConnection connection, DbTransaction transaction, string folderKey, IEnumerable<SaveFolderPermissionCommand> permissions, CancellationToken cancellationToken)
    {
        foreach (var permission in NormalizePermissions(permissions))
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO folder_template_permission(id,folder_key,principal_type,principal_key,access_mask) VALUES(@Id,@FolderKey,@PrincipalType,@PrincipalKey,@AccessMask)",
                new { Id = Guid.NewGuid(), FolderKey = folderKey, PrincipalType = permission.PrincipalType.ToString(), permission.PrincipalKey, AccessMask = (int)permission.Access }, transaction, cancellationToken: cancellationToken));
    }

    private static async Task InsertProjectPermissionsAsync(DbConnection connection, DbTransaction transaction, Guid folderId, IEnumerable<SaveFolderPermissionCommand> permissions, CancellationToken cancellationToken)
    {
        foreach (var permission in NormalizePermissions(permissions))
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO project_folder_permission(id,folder_id,principal_type,principal_key,access_mask) VALUES(@Id,@FolderId,@PrincipalType,@PrincipalKey,@AccessMask)",
                new { Id = Guid.NewGuid(), FolderId = folderId, PrincipalType = permission.PrincipalType.ToString(), permission.PrincipalKey, AccessMask = (int)permission.Access }, transaction, cancellationToken: cancellationToken));
    }

    private static IReadOnlyList<SaveFolderPermissionCommand> NormalizePermissions(IEnumerable<SaveFolderPermissionCommand> permissions)
    {
        var result = permissions.Select(item => item with { PrincipalKey = item.PrincipalKey.Trim() }).ToArray();
        if (result.Any(item => string.IsNullOrWhiteSpace(item.PrincipalKey))) throw new PdmRuleException("权限主体不能为空。");
        if (result.GroupBy(item => (item.PrincipalType, item.PrincipalKey), new PrincipalComparer()).Any(group => group.Count() > 1))
            throw new PdmRuleException("同一目录不能重复配置相同权限主体。");
        return result;
    }

    private sealed class PrincipalComparer : IEqualityComparer<(FolderPrincipalType Type, string Key)>
    {
        public bool Equals((FolderPrincipalType Type, string Key) x, (FolderPrincipalType Type, string Key) y) => x.Type == y.Type && string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((FolderPrincipalType Type, string Key) obj) => HashCode.Combine(obj.Type, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key));
    }

    private static FolderPermissionRule MapRule(FolderPermissionRow row) => MapRule(row.Id, row.PrincipalType, row.PrincipalKey, row.AccessMask);
    private static FolderPermissionRule MapRule(Guid id, string type, string key, int mask) => new(id, Enum.Parse<FolderPrincipalType>(type), key, (FolderAccess)mask);
    private static ProjectFolder MapFolder(ProjectFolderRow row) => new(row.Id, row.RootProjectId, row.ParentFolderId, row.TargetProjectId,
        row.FolderKey, row.TemplateKey, row.Name, row.Purpose, row.SortOrder, row.IsSystem, row.InheritPermissions);

    /// <summary>按目录键读取项目下的系统目录（如"机械发布/电气发布"），不做账号权限过滤。</summary>
    public async Task<ProjectFolder?> FindProjectFolderByKeyAsync(Guid projectId, string folderKey, CancellationToken cancellationToken)
    {
        await EnsureProjectFolderTreeAsync(projectId, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var rootId = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT COALESCE(root_project_id,id) FROM project WHERE id=@ProjectId",
            new { ProjectId = projectId }, cancellationToken: cancellationToken));
        var row = await connection.QuerySingleOrDefaultAsync<ProjectFolderRow>(new CommandDefinition(
            "SELECT id,root_project_id,parent_folder_id,target_project_id,folder_key,template_key,name,purpose,sort_order,is_system,inherit_permissions FROM project_folder WHERE root_project_id=@RootId AND folder_key=@FolderKey",
            new { RootId = rootId, FolderKey = folderKey }, cancellationToken: cancellationToken));
        return row is null ? null : MapFolder(row);
    }

    private sealed class FolderProjectRow { public Guid Id { get; init; } public string Code { get; init; } = string.Empty; public Guid? ParentProjectId { get; init; } public Guid? RootProjectId { get; init; } public int? ChildSequence { get; init; } }
    private sealed class FolderTemplateRow { public string FolderKey { get; init; } = string.Empty; public string? ParentKey { get; init; } public string Name { get; init; } = string.Empty; public ProjectFolderPurpose Purpose { get; init; } public int SortOrder { get; init; } public bool IsSystem { get; init; } public bool InheritPermissions { get; init; } }
    private sealed class ProjectFolderRow { public Guid Id { get; init; } public Guid RootProjectId { get; init; } public Guid? ParentFolderId { get; init; } public Guid? TargetProjectId { get; init; } public string FolderKey { get; init; } = string.Empty; public string TemplateKey { get; init; } = string.Empty; public string Name { get; init; } = string.Empty; public ProjectFolderPurpose Purpose { get; init; } public int SortOrder { get; init; } public bool IsSystem { get; init; } public bool InheritPermissions { get; init; } }
    private sealed class FolderPermissionRow { public Guid Id { get; init; } public Guid FolderId { get; init; } public string PrincipalType { get; init; } = string.Empty; public string PrincipalKey { get; init; } = string.Empty; public int AccessMask { get; init; } }
    private sealed class TemplatePermissionRow { public Guid Id { get; init; } public string FolderKey { get; init; } = string.Empty; public string PrincipalType { get; init; } = string.Empty; public string PrincipalKey { get; init; } = string.Empty; public int AccessMask { get; init; } }
}
