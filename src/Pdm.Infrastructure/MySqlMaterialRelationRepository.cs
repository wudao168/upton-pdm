using System.Data.Common;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class MySqlMaterialRelationRepository : IMaterialRelationRepository
{
    private readonly string connectionString;

    public MySqlMaterialRelationRepository(IOptions<PdmDatabaseOptions> options)
    {
        connectionString = options.Value.ConnectionString;
        if (string.IsNullOrWhiteSpace(connectionString)) throw new InvalidOperationException("PLM MySQL连接字符串未配置。 ");
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public Task<IReadOnlyList<MaterialRelationTemplate>> ListTemplatesAsync(bool includeDraft, CancellationToken cancellationToken) =>
        LoadTemplatesAsync(includeDraft, null, cancellationToken);

    public Task<IReadOnlyList<MaterialRelationTemplate>> ListRetiredRevisionsAsync(IReadOnlyCollection<Guid> revisionIds, CancellationToken cancellationToken) =>
        revisionIds.Count == 0 ? Task.FromResult<IReadOnlyList<MaterialRelationTemplate>>([]) : LoadTemplatesAsync(false, revisionIds, cancellationToken);

    private async Task<IReadOnlyList<MaterialRelationTemplate>> LoadTemplatesAsync(bool includeDraft, IReadOnlyCollection<Guid>? retiredRevisionIds, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var query = new { IncludeDraft = includeDraft, Retired = retiredRevisionIds is not null, RevisionIds = retiredRevisionIds ?? [] };
        var rows = (await connection.QueryAsync<RelationRow>(new CommandDefinition("""
            SELECT t.id TemplateId,t.main_material_id MainMaterialId,COALESCE(mm.material_code,mk.kit_code) MainMaterialCode,COALESCE(mm.name,mk.name) MainMaterialName,
                   t.name TemplateName,t.is_archived IsArchived,t.updated_by TemplateUpdatedBy,t.updated_at TemplateUpdatedAt,t.row_version TemplateRowVersion,
                   r.id RevisionId,r.version_no RevisionVersion,r.revision_state RevisionState,r.change_note ChangeNote,
                   r.created_by RevisionCreatedBy,r.created_at RevisionCreatedAt,r.published_by PublishedBy,r.published_at PublishedAt,r.row_version RevisionRowVersion,
                   g.id GroupId,g.name GroupName,g.is_required IsRequired,g.selection_mode SelectionMode,g.min_selection MinSelection,
                   g.max_selection MaxSelection,g.auto_select_unique AutoSelectUnique,g.sort_order GroupSortOrder,
                   o.id OptionId,o.material_id OptionMaterialId,om.material_code OptionMaterialCode,om.name OptionMaterialName,
                   om.material_kind OptionMaterialKind,om.unit_code OptionUnitCode,om.specification OptionSpecification,om.brand OptionBrand,
                   o.quantity_mode QuantityMode,o.quantity_per_set QuantityPerSet,
                   o.is_default IsDefault,o.sort_order OptionSortOrder,o.selection_advice SelectionAdvice
            FROM material_relation_template t
            LEFT JOIN material_master mm ON mm.id=t.main_material_id
            LEFT JOIN engineering_kit mk ON mk.id=t.main_material_id
            LEFT JOIN material_relation_revision r ON r.template_id=t.id
                AND (r.revision_state IN ('Published','Draft') OR (@Retired=1 AND r.revision_state='Superseded'))
            LEFT JOIN material_relation_group g ON g.revision_id=r.id
            LEFT JOIN material_relation_option o ON o.group_id=g.id
            LEFT JOIN material_master om ON om.id=o.material_id
            WHERE (@Retired=0 AND (@IncludeDraft=1 OR r.revision_state='Published'))
                OR (@Retired=1 AND t.is_archived=1 AND r.revision_state<>'Draft' AND r.id IN @RevisionIds)
            ORDER BY MainMaterialCode,r.version_no,g.sort_order,o.sort_order
            """, query, cancellationToken: cancellationToken))).ToArray();
        var mains = (await connection.QueryAsync<MainRow>(new CommandDefinition("""
            SELECT rm.revision_id RevisionId,rm.material_id MaterialId,COALESCE(mm.material_code,mk.kit_code) MaterialCode,COALESCE(mm.name,mk.name) MaterialName,
                   COALESCE(mm.specification,mk.kit_model) Specification,COALESCE(mm.brand,mk.brand) Brand,COALESCE(mm.remark,mk.description) Remark
            FROM material_relation_revision_main rm
            JOIN material_relation_revision r ON r.id=rm.revision_id
            LEFT JOIN material_master mm ON mm.id=rm.material_id
            LEFT JOIN engineering_kit mk ON mk.id=rm.material_id
            WHERE (@Retired=0 AND (r.revision_state='Published' OR (@IncludeDraft=1 AND r.revision_state='Draft')))
                OR (@Retired=1 AND r.id IN @RevisionIds)
            ORDER BY MaterialCode
            """, query, cancellationToken: cancellationToken))).ToArray();
        return MapTemplates(rows, includeDraft, mains, retiredRevisionIds is not null);
    }

    public async Task<MaterialRelationTemplate> SetActiveAsync(Guid templateId, bool isActive, long expectedRowVersion, string actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        var key = new { Id = templateId };
        var header = await LockTemplateAsync(connection, transaction, templateId, cancellationToken);
        if (header.RowVersion != expectedRowVersion) throw new PdmConflictException("关联配置已被修改，请刷新后重试。");
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM material_relation_revision WHERE template_id=@Id AND revision_state='Published')", key, transaction, cancellationToken: cancellationToken)))
            throw new PdmRuleException("关联配置发布后才可停用或恢复启用。");
        if (isActive && header.IsArchived)
        {
            var mainIds = (await connection.QueryAsync<Guid>(new CommandDefinition("""
                SELECT DISTINCT m.material_id FROM material_relation_revision_main m
                JOIN material_relation_revision r ON r.id=m.revision_id
                WHERE r.template_id=@Id AND r.revision_state IN ('Draft','Published')
                """, key, transaction, cancellationToken: cancellationToken))).ToArray();
            if (mainIds.Length == 0) mainIds = [header.MainMaterialId];
            await connection.QueryAsync<Guid>(new CommandDefinition("SELECT id FROM material_master WHERE id IN @MainIds ORDER BY id FOR UPDATE",
                new { MainIds = mainIds }, transaction, cancellationToken: cancellationToken));
            await connection.QueryAsync<Guid>(new CommandDefinition("SELECT id FROM engineering_kit WHERE id IN @MainIds ORDER BY id FOR UPDATE",
                new { MainIds = mainIds }, transaction, cancellationToken: cancellationToken));
            var conflict = await connection.QueryFirstOrDefaultAsync<string>(new CommandDefinition("""
                SELECT t.name FROM material_relation_revision_main m
                JOIN material_relation_revision r ON r.id=m.revision_id
                JOIN material_relation_template t ON t.id=r.template_id
                WHERE m.material_id IN @MainIds AND r.revision_state IN ('Draft','Published') AND t.id<>@Id AND t.is_archived=0
                LIMIT 1
                """, new { Id = templateId, MainIds = mainIds }, transaction, cancellationToken: cancellationToken));
            if (conflict is not null) throw new PdmConflictException($"主料已归属配置“{conflict}”，请调整该配置后再恢复启用。");
        }
        if (header.IsArchived == isActive)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE material_relation_template SET is_archived=@Archived,updated_by=@Actor,updated_at=@Now,row_version=row_version+1 WHERE id=@Id
                """, new { Id = templateId, Archived = !isActive, Actor = actor, Now = now.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return (await ListTemplatesAsync(true, cancellationToken)).Single(item => item.Id == templateId);
    }

    public async Task DeleteDraftAsync(Guid templateId, long expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var header = await LockTemplateAsync(connection, transaction, templateId, cancellationToken);
        if (header.RowVersion != expectedRowVersion) throw new PdmConflictException("关联配置已被修改，请刷新后重试。");
        var key = new { Id = templateId };
        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(SELECT 1 FROM material_relation_revision WHERE template_id=@Id AND (revision_state<>'Draft' OR published_at IS NOT NULL))
            """, key, transaction, cancellationToken: cancellationToken)))
            throw new PdmRuleException("已发布过的关联配置请使用停用操作。");
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM material_relation_template WHERE id=@Id", key, transaction, cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.Number == 1451)
        {
            throw new PdmConflictException("此关联配置已有引用，请解除引用后再删除。");
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<TemplateLockRow> LockTemplateAsync(MySqlConnection connection, MySqlTransaction transaction, Guid templateId, CancellationToken cancellationToken) =>
        await connection.QuerySingleOrDefaultAsync<TemplateLockRow>(new CommandDefinition(
            "SELECT id Id,main_material_id MainMaterialId,row_version RowVersion,is_archived IsArchived FROM material_relation_template WHERE id=@Id FOR UPDATE",
            new { Id = templateId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("关联配置不存在。");

    public async Task<MaterialRelationTemplate> SaveDraftAsync(Guid? templateId, SaveMaterialRelationTemplateCommand command, string mainMaterialCode, string mainMaterialName, IReadOnlyList<MaterialRelationGroup> groups, string actor, DateTimeOffset now, CancellationToken cancellationToken, IReadOnlyList<MaterialRelationMainMaterial>? mainMaterials = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var effectiveTemplateId = templateId ?? Guid.NewGuid();
        var header = templateId.HasValue ? await connection.QuerySingleOrDefaultAsync<TemplateLockRow>(new CommandDefinition(
            "SELECT id Id,main_material_id MainMaterialId,row_version RowVersion,is_archived IsArchived FROM material_relation_template WHERE id=@Id FOR UPDATE",
            new { Id = effectiveTemplateId }, transaction, cancellationToken: cancellationToken)) : null;
        if (templateId.HasValue && header is null) throw new PdmNotFoundException("配套模板不存在。");
        if (header?.IsArchived == true) throw new PdmRuleException("请先恢复启用该关联配置，再维护草稿。");
        mainMaterials ??= [new(command.MainMaterialId, mainMaterialCode, mainMaterialName)];
        var mainIds = mainMaterials.Select(item => item.MaterialId).Distinct().ToArray();
        var locked = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM material_master WHERE id IN @MainIds ORDER BY id FOR UPDATE", new { MainIds = mainIds }, transaction, cancellationToken: cancellationToken))).ToArray();
        var lockedKits = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM engineering_kit WHERE id IN @MainIds AND is_active=1 AND current_released_revision_id IS NOT NULL ORDER BY id FOR UPDATE", new { MainIds = mainIds }, transaction, cancellationToken: cancellationToken))).ToArray();
        if (locked.Concat(lockedKits).Distinct().Count() != mainIds.Length) throw new PdmConflictException("主料信息已发生变化，请刷新后重试。");
        foreach (var id in locked)
            await connection.ExecuteAsync(new CommandDefinition("INSERT INTO material_relation_main_source(id,material_id) VALUES(@Id,@Id) ON DUPLICATE KEY UPDATE id=id", new { Id = id }, transaction, cancellationToken: cancellationToken));
        foreach (var id in lockedKits)
            await connection.ExecuteAsync(new CommandDefinition("INSERT INTO material_relation_main_source(id,kit_id) VALUES(@Id,@Id) ON DUPLICATE KEY UPDATE id=id", new { Id = id }, transaction, cancellationToken: cancellationToken));
        var conflicts = await connection.QueryAsync<MainConflictRow>(new CommandDefinition("""
            SELECT rm.material_id MaterialId,r.template_id TemplateId
            FROM material_relation_revision_main rm JOIN material_relation_revision r ON r.id=rm.revision_id
            WHERE rm.material_id IN @MainIds AND r.template_id<>@TemplateId AND r.revision_state IN ('Draft','Published')
            FOR UPDATE
            """, new { MainIds = mainIds, TemplateId = effectiveTemplateId }, transaction, cancellationToken: cancellationToken));
        foreach (var conflict in conflicts)
        {
            var owner = await connection.QuerySingleAsync<MainOwnerRow>(new CommandDefinition(
                "SELECT name Name,is_archived IsArchived FROM material_relation_template WHERE id=@Id", new { Id = conflict.TemplateId }, transaction, cancellationToken: cancellationToken));
            if (!owner.IsArchived) throw new PdmConflictException($"主料{mainMaterials.First(item => item.MaterialId == conflict.MaterialId).MaterialCode}已归属配置“{owner.Name}”，请先调整原配置的主料范围并发布。");
        }
        if (header is null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO material_relation_template(id,main_material_id,name,is_archived,created_by,created_at,updated_by,updated_at,row_version)
                VALUES(@Id,@MainMaterialId,@Name,0,@Actor,@Now,@Actor,@Now,1)
                """, new { Id = effectiveTemplateId, command.MainMaterialId, command.Name, Actor = actor, Now = now.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        }

        var draft = await connection.QuerySingleOrDefaultAsync<RevisionLockRow>(new CommandDefinition(
            "SELECT id Id,version_no Version,row_version RowVersion FROM material_relation_revision WHERE template_id=@TemplateId AND revision_state='Draft' FOR UPDATE",
            new { TemplateId = effectiveTemplateId }, transaction, cancellationToken: cancellationToken));
        Guid revisionId;
        if (draft is null)
        {
            if (command.ExpectedRevisionRowVersion.HasValue) throw new PdmConflictException("草稿已发布或已发生变化，请刷新后重新维护。");
            var version = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COALESCE(MAX(version_no),0)+1 FROM material_relation_revision WHERE template_id=@TemplateId",
                new { TemplateId = effectiveTemplateId }, transaction, cancellationToken: cancellationToken));
            revisionId = Guid.NewGuid();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO material_relation_revision(id,template_id,version_no,revision_state,change_note,created_by,created_at,row_version)
                VALUES(@Id,@TemplateId,@Version,'Draft',@ChangeNote,@Actor,@Now,1)
                """, new { Id = revisionId, TemplateId = effectiveTemplateId, Version = version, command.ChangeNote, Actor = actor, Now = now.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        }
        else
        {
            if (command.ExpectedRevisionRowVersion.HasValue && draft.RowVersion != command.ExpectedRevisionRowVersion.Value)
                throw new PdmConflictException("配套模板草稿已被其他用户修改，请刷新后重试。");
            revisionId = draft.Id;
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM material_relation_group WHERE revision_id=@RevisionId", new { RevisionId = revisionId }, transaction, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE material_relation_revision SET change_note=@ChangeNote,row_version=row_version+1 WHERE id=@RevisionId
                """, new { RevisionId = revisionId, command.ChangeNote }, transaction, cancellationToken: cancellationToken));
        }

        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM material_relation_revision_main WHERE revision_id=@RevisionId", new { RevisionId = revisionId }, transaction, cancellationToken: cancellationToken));
        foreach (var mainId in mainIds)
            await connection.ExecuteAsync(new CommandDefinition("INSERT INTO material_relation_revision_main(revision_id,material_id) VALUES(@RevisionId,@MaterialId)",
                new { RevisionId = revisionId, MaterialId = mainId }, transaction, cancellationToken: cancellationToken));
        foreach (var group in groups)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO material_relation_group(id,revision_id,name,is_required,selection_mode,min_selection,max_selection,auto_select_unique,sort_order)
                VALUES(@Id,@RevisionId,@Name,@IsRequired,@SelectionMode,@MinSelection,@MaxSelection,@AutoSelectUnique,@SortOrder)
                """, new { group.Id, RevisionId = revisionId, group.Name, group.IsRequired, SelectionMode = group.SelectionMode.ToString(), group.MinSelection, group.MaxSelection, group.AutoSelectUnique, group.SortOrder }, transaction, cancellationToken: cancellationToken));
            foreach (var option in group.Options)
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO material_relation_option(id,group_id,material_id,quantity_mode,quantity_per_set,is_default,sort_order,selection_advice)
                    VALUES(@Id,@GroupId,@MaterialId,@QuantityMode,@QuantityPerSet,@IsDefault,@SortOrder,@SelectionAdvice)
                    """, new { option.Id, GroupId = group.Id, option.MaterialId, QuantityMode = option.QuantityMode.ToString(), option.QuantityPerSet, option.IsDefault, option.SortOrder, option.SelectionAdvice }, transaction, cancellationToken: cancellationToken));
        }
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE material_relation_template SET name=@Name,updated_by=@Actor,updated_at=@Now,row_version=row_version+1 WHERE id=@Id
            """, new { Id = effectiveTemplateId, command.Name, Actor = actor, Now = now.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return (await ListTemplatesAsync(true, cancellationToken)).Single(item => item.Id == effectiveTemplateId);
    }

    public async Task<MaterialRelationTemplate> PublishAsync(Guid templateId, Guid revisionId, long expectedRowVersion, string actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var header = await LockTemplateAsync(connection, transaction, templateId, cancellationToken);
        if (header.IsArchived) throw new PdmRuleException("请先恢复启用该关联配置，再发布草稿。");
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE material_relation_revision SET revision_state='Superseded',row_version=row_version+1
            WHERE template_id=@TemplateId AND revision_state='Published'
            """, new { TemplateId = templateId }, transaction, cancellationToken: cancellationToken));
        _ = affected;
        affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE material_relation_revision
            SET revision_state='Published',published_by=@Actor,published_at=@Now,row_version=row_version+1
            WHERE id=@RevisionId AND template_id=@TemplateId AND revision_state='Draft' AND row_version=@ExpectedRowVersion
            """, new { RevisionId = revisionId, TemplateId = templateId, ExpectedRowVersion = expectedRowVersion, Actor = actor, Now = now.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("配套模板草稿已被其他用户修改，请刷新后重试。");
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE material_relation_template SET updated_by=@Actor,updated_at=@Now,row_version=row_version+1 WHERE id=@TemplateId
            """, new { TemplateId = templateId, Actor = actor, Now = now.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return (await ListTemplatesAsync(true, cancellationToken)).Single(item => item.Id == templateId);
    }

    public async Task<IReadOnlyList<MaterialRelationSelection>> ListSelectionsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadSelectionsAsync(connection, null, projectId, cancellationToken);
    }

    internal static async Task<IReadOnlyList<MaterialRelationSelection>> ReadSelectionsAsync(DbConnection connection,
        DbTransaction? transaction, Guid projectId, CancellationToken cancellationToken)
    {
        var rows = await connection.QueryAsync<SelectionRow>(new CommandDefinition("""
            SELECT project_id ProjectId,main_bom_item_id MainBomItemId,accessory_bom_item_id AccessoryBomItemId,
                   revision_id RevisionId,group_id GroupId,option_id OptionId,expected_quantity ExpectedQuantity,
                   updated_by UpdatedBy,updated_at UpdatedAt
            FROM material_relation_selection WHERE project_id=@ProjectId
            """ + (transaction is null ? "" : " FOR UPDATE"), new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        return rows.Select(item => new MaterialRelationSelection(item.ProjectId, item.MainBomItemId, item.AccessoryBomItemId, item.RevisionId,
            item.GroupId, item.OptionId, item.ExpectedQuantity, item.UpdatedBy, new DateTimeOffset(item.UpdatedAt, TimeSpan.Zero))).ToArray();
    }

    public async Task ReplaceSelectionsAsync(Guid projectId, Guid mainBomItemId, IReadOnlyList<MaterialRelationSelection> selections, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await WriteSelectionsAsync(connection, transaction, projectId, mainBomItemId, selections, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static async Task WriteSelectionsAsync(DbConnection connection, DbTransaction transaction, Guid projectId,
        Guid mainBomItemId, IReadOnlyList<MaterialRelationSelection> selections, CancellationToken cancellationToken)
    {
        const string retainSources = """
            INSERT IGNORE INTO material_relation_item_source(project_id,accessory_bom_item_id,main_bom_item_id)
            SELECT project_id,accessory_bom_item_id,main_bom_item_id FROM material_relation_selection
            WHERE project_id=@ProjectId AND main_bom_item_id=@MainBomItemId
            """;
        await connection.ExecuteAsync(new CommandDefinition(retainSources, new { ProjectId = projectId, MainBomItemId = mainBomItemId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM material_relation_selection WHERE project_id=@ProjectId AND main_bom_item_id=@MainBomItemId",
            new { ProjectId = projectId, MainBomItemId = mainBomItemId }, transaction, cancellationToken: cancellationToken));
        foreach (var item in selections)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO material_relation_selection(project_id,main_bom_item_id,accessory_bom_item_id,revision_id,group_id,option_id,expected_quantity,updated_by,updated_at)
                VALUES(@ProjectId,@MainBomItemId,@AccessoryBomItemId,@RevisionId,@GroupId,@OptionId,@ExpectedQuantity,@UpdatedBy,@UpdatedAt)
                """, new { item.ProjectId, item.MainBomItemId, item.AccessoryBomItemId, item.RevisionId, item.GroupId, item.OptionId, item.ExpectedQuantity, item.UpdatedBy, UpdatedAt = item.UpdatedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(retainSources, new { ProjectId = projectId, MainBomItemId = mainBomItemId }, transaction, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<Guid>> ListRelatedMainBomItemIdsAsync(Guid projectId, IReadOnlyCollection<Guid> accessoryIds, CancellationToken ct)
    {
        if (accessoryIds.Count == 0) return [];
        await using var connection = await OpenAsync(ct);
        return (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT main_bom_item_id FROM material_relation_item_source WHERE project_id=@ProjectId AND accessory_bom_item_id IN @Ids
            UNION SELECT main_bom_item_id FROM material_relation_selection WHERE project_id=@ProjectId AND accessory_bom_item_id IN @Ids
            """, new { ProjectId = projectId, Ids = accessoryIds }, cancellationToken: ct))).ToArray();
    }

    public async Task<IReadOnlyList<MaterialRelationReview>> ListReviewsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadReviewsAsync(connection, null, projectId, cancellationToken);
    }

    internal static async Task<IReadOnlyList<MaterialRelationReview>> ReadReviewsAsync(DbConnection connection,
        DbTransaction? transaction, Guid projectId, CancellationToken cancellationToken)
    {
        var rows = await connection.QueryAsync<ReviewRow>(new CommandDefinition("""
            SELECT project_id ProjectId,main_bom_item_id MainBomItemId,revision_id RevisionId,group_id GroupId,
                   decision Decision,main_quantity MainQuantity,reason Reason,updated_by UpdatedBy,updated_at UpdatedAt,bom_fingerprint BomFingerprint
            FROM material_relation_review WHERE project_id=@ProjectId
            """ + (transaction is null ? "" : " FOR UPDATE"), new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        return rows.Select(item => new MaterialRelationReview(item.ProjectId, item.MainBomItemId, item.RevisionId, item.GroupId,
            Enum.Parse<MaterialRelationReviewDecision>(item.Decision), item.MainQuantity, item.Reason, item.UpdatedBy,
            new DateTimeOffset(item.UpdatedAt, TimeSpan.Zero), item.BomFingerprint)).ToArray();
    }

    public async Task ReplaceReviewsAsync(Guid projectId, Guid mainBomItemId, IReadOnlyList<MaterialRelationReview> reviews, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await WriteReviewsAsync(connection, transaction, projectId, mainBomItemId, reviews, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static async Task WriteReviewsAsync(DbConnection connection, DbTransaction transaction, Guid projectId,
        Guid mainBomItemId, IReadOnlyList<MaterialRelationReview> reviews, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM material_relation_review WHERE project_id=@ProjectId AND main_bom_item_id=@MainBomItemId",
            new { ProjectId = projectId, MainBomItemId = mainBomItemId }, transaction, cancellationToken: cancellationToken));
        foreach (var item in reviews)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO material_relation_review(project_id,main_bom_item_id,revision_id,group_id,decision,main_quantity,reason,updated_by,updated_at,bom_fingerprint)
                VALUES(@ProjectId,@MainBomItemId,@RevisionId,@GroupId,@Decision,@MainQuantity,@Reason,@UpdatedBy,@UpdatedAt,@BomFingerprint)
                """, new { item.ProjectId, item.MainBomItemId, item.RevisionId, item.GroupId, Decision = item.Decision.ToString(), item.MainQuantity, item.Reason, item.UpdatedBy, UpdatedAt = item.UpdatedAt.UtcDateTime, item.BomFingerprint }, transaction, cancellationToken: cancellationToken));
    }

    private async Task<MySqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static IReadOnlyList<MaterialRelationTemplate> MapTemplates(IReadOnlyList<RelationRow> rows, bool includeDraft, IReadOnlyList<MainRow> mains, bool retired)
    {
        return rows.GroupBy(row => (row.TemplateId, RevisionId: retired ? row.RevisionId : null)).Select(templateRows =>
        {
            var header = templateRows.First();
            MaterialRelationRevision? Revision(string state)
            {
                var revisionRows = templateRows.Where(row => string.Equals(row.RevisionState, state, StringComparison.OrdinalIgnoreCase) && row.RevisionId.HasValue).ToArray();
                if (revisionRows.Length == 0) return null;
                var first = revisionRows[0];
                var groups = revisionRows.Where(row => row.GroupId.HasValue).GroupBy(row => row.GroupId!.Value).Select(groupRows =>
                {
                    var group = groupRows.First();
                    var options = groupRows.Where(row => row.OptionId.HasValue).Select(row => new MaterialRelationOption(row.OptionId!.Value, row.OptionMaterialId!.Value,
                        row.OptionMaterialCode!, row.OptionMaterialName!, Enum.Parse<MaterialKind>(row.OptionMaterialKind!), row.OptionUnitCode!,
                        Enum.Parse<MaterialRelationQuantityMode>(row.QuantityMode!), row.QuantityPerSet!.Value, row.IsDefault!.Value, row.OptionSortOrder!.Value,
                        row.SelectionAdvice, row.OptionSpecification, row.OptionBrand)).ToArray();
                    return new MaterialRelationGroup(group.GroupId!.Value, group.GroupName!, group.IsRequired!.Value,
                        Enum.Parse<MaterialRelationSelectionMode>(group.SelectionMode!), group.MinSelection!.Value, group.MaxSelection,
                        group.AutoSelectUnique!.Value, group.GroupSortOrder!.Value, options);
                }).OrderBy(group => group.SortOrder).ToArray();
                return new MaterialRelationRevision(first.RevisionId!.Value, first.RevisionVersion!.Value, Enum.Parse<MaterialRelationRevisionState>(first.RevisionState!),
                    first.ChangeNote, first.RevisionCreatedBy!, new DateTimeOffset(first.RevisionCreatedAt!.Value, TimeSpan.Zero), first.PublishedBy,
                    first.PublishedAt.HasValue ? new DateTimeOffset(first.PublishedAt.Value, TimeSpan.Zero) : null, first.RevisionRowVersion!.Value, groups)
                { MainMaterials = mains.Where(item => item.RevisionId == first.RevisionId).Select(item => new MaterialRelationMainMaterial(item.MaterialId, item.MaterialCode, item.MaterialName, item.Specification, item.Brand, item.Remark)).ToArray() };
            }
            return new MaterialRelationTemplate(header.TemplateId, header.MainMaterialId, header.MainMaterialCode, header.MainMaterialName, header.TemplateName,
                header.IsArchived, Revision(retired ? header.RevisionState! : "Published"), includeDraft ? Revision("Draft") : null, header.TemplateUpdatedBy,
                new DateTimeOffset(header.TemplateUpdatedAt, TimeSpan.Zero), header.TemplateRowVersion);
        }).ToArray();
    }

    private sealed record TemplateLockRow(Guid Id, Guid MainMaterialId, long RowVersion, bool IsArchived);
    private sealed record MainRow(Guid RevisionId, Guid MaterialId, string MaterialCode, string MaterialName, string? Specification, string? Brand, string? Remark);
    private sealed record MainConflictRow(Guid MaterialId, Guid TemplateId);
    private sealed record MainOwnerRow(string Name, bool IsArchived);
    private sealed record RevisionLockRow(Guid Id, int Version, long RowVersion);
    private sealed record SelectionRow(Guid ProjectId, Guid MainBomItemId, Guid AccessoryBomItemId, Guid RevisionId, Guid GroupId, Guid OptionId, decimal ExpectedQuantity, string UpdatedBy, DateTime UpdatedAt);
    private sealed record ReviewRow(Guid ProjectId, Guid MainBomItemId, Guid RevisionId, Guid GroupId, string Decision, decimal MainQuantity, string? Reason, string UpdatedBy, DateTime UpdatedAt, string? BomFingerprint);
    private sealed record RelationRow
    {
        public Guid TemplateId { get; init; }
        public Guid MainMaterialId { get; init; }
        public string MainMaterialCode { get; init; } = "";
        public string MainMaterialName { get; init; } = "";
        public string TemplateName { get; init; } = "";
        public bool IsArchived { get; init; }
        public string TemplateUpdatedBy { get; init; } = "";
        public DateTime TemplateUpdatedAt { get; init; }
        public long TemplateRowVersion { get; init; }
        public Guid? RevisionId { get; init; }
        public int? RevisionVersion { get; init; }
        public string? RevisionState { get; init; }
        public string? ChangeNote { get; init; }
        public string? RevisionCreatedBy { get; init; }
        public DateTime? RevisionCreatedAt { get; init; }
        public string? PublishedBy { get; init; }
        public DateTime? PublishedAt { get; init; }
        public long? RevisionRowVersion { get; init; }
        public Guid? GroupId { get; init; }
        public string? GroupName { get; init; }
        public bool? IsRequired { get; init; }
        public string? SelectionMode { get; init; }
        public int? MinSelection { get; init; }
        public int? MaxSelection { get; init; }
        public bool? AutoSelectUnique { get; init; }
        public int? GroupSortOrder { get; init; }
        public Guid? OptionId { get; init; }
        public Guid? OptionMaterialId { get; init; }
        public string? OptionMaterialCode { get; init; }
        public string? OptionMaterialName { get; init; }
        public string? OptionMaterialKind { get; init; }
        public string? OptionUnitCode { get; init; }
        public string? OptionSpecification { get; init; }
        public string? OptionBrand { get; init; }
        public string? QuantityMode { get; init; }
        public decimal? QuantityPerSet { get; init; }
        public bool? IsDefault { get; init; }
        public int? OptionSortOrder { get; init; }
        public string? SelectionAdvice { get; init; }
    }
}
