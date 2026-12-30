using System.Data.Common;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    public async Task<IReadOnlyList<PdmDocument>> ListCheckedOutDocumentsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<DocumentRow>(new CommandDefinition(
            """
            SELECT id,project_id,folder_id,drawing_number,name,file_name,kind,lifecycle_state,revision_label,
                   checked_out_by,checked_out_at,checkout_session_id,checkout_machine,checkout_last_heartbeat_at,
                   checkout_lease_expires_at,checkout_release_requested_by,checkout_release_requested_at,
                   checkout_release_request_reason,updated_at
            FROM document WHERE checked_out_by IS NOT NULL ORDER BY checked_out_at
            """, cancellationToken: cancellationToken));
        return rows.Select(row => MapDocument(row)).ToArray();
    }

    public Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return CheckoutAsync(documentId, actor, Guid.NewGuid(), "legacy-client", now.AddMinutes(15), null, cancellationToken);
    }

    public async Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, Guid sessionId, string machineName, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
        => await CheckoutAsync(documentId, actor, sessionId, machineName, leaseExpiresAt, null, cancellationToken);

    public async Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, Guid sessionId, string machineName, DateTimeOffset leaseExpiresAt, Guid? drawingReviewWritebackId, CancellationToken cancellationToken)
    {
        if (sessionId == Guid.Empty) throw new PdmRuleException("编辑会话编号不能为空。");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var lockedDocumentId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM document WHERE id=@DocumentId FOR UPDATE",
            new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken));
        if (!lockedDocumentId.HasValue) throw new PdmNotFoundException("图档不存在。 ");
        await RequireHandoffRecipientAsync(connection, transaction, documentId, actor, cancellationToken);
        var drawingReviewLocked = await IsDocumentUnderActiveDrawingReviewAsync(connection, transaction, documentId, cancellationToken);
        var controlledWriteback = drawingReviewWritebackId.HasValue
            && await IsActiveDrawingReviewWritebackAsync(connection, transaction, documentId, drawingReviewWritebackId.Value, cancellationToken);
        if (drawingReviewWritebackId.HasValue
            && !await IsActivePropertyWritebackAsync(connection, transaction, documentId, drawingReviewWritebackId.Value, cancellationToken))
            throw new PdmConflictException("审核标记回写任务已结束或已失效，不能重新获取编辑权限。");
        if (drawingReviewLocked && !controlledWriteback)
            throw new PdmConflictException("图档正在进行图纸审核，不能获取编辑权限。");
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE document
            SET checked_out_by=@Actor,
                checked_out_at=COALESCE(checked_out_at,@Now),
                checkout_session_id=@SessionId,
                checkout_machine=@MachineName,
                checkout_last_heartbeat_at=@Now,
                checkout_lease_expires_at=@LeaseExpiresAt,
                checkout_release_requested_by=NULL,
                checkout_release_requested_at=NULL,
                checkout_release_request_reason=NULL,
                updated_at=@Now,
                row_version=row_version+1
            WHERE id=@DocumentId
              AND lifecycle_state NOT IN ('InReview','Obsolete')
              AND (checked_out_by IS NULL
                   OR (checked_out_by=@Actor
                       AND (checkout_machine=@MachineName OR checkout_machine IS NULL OR checkout_machine='')))
            """,
            new { DocumentId = documentId, Actor = actor, SessionId = sessionId, MachineName = machineName.Trim(), Now = now, LeaseExpiresAt = leaseExpiresAt.UtcDateTime },
            transaction,
            cancellationToken: cancellationToken));
        if (affected != 1)
        {
            var current = await FindDocumentAsync(connection, transaction, documentId, cancellationToken);
            if (current?.State == DocumentLifecycleState.InReview) throw new PdmConflictException("图档正在发布审批，不能获取编辑权限。");
            throw current is null
                ? new PdmNotFoundException("图档不存在。 ")
                : new PdmConflictException($"图档正在由{current.CheckedOutBy}编辑。 ");
        }

        var updated = await FindDocumentAsync(connection, transaction, documentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在。 ");
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM document_edit_handoff WHERE document_id=@documentId", new { documentId }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<IReadOnlyList<Guid>> HeartbeatCheckoutSessionAsync(Guid sessionId, string actor, string machineName, IReadOnlyList<Guid> documentIds, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        if (sessionId == Guid.Empty || documentIds.Count == 0) return [];
        var ids = documentIds.Distinct().ToArray();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE document
            SET checkout_machine=@MachineName,checkout_last_heartbeat_at=@Now,checkout_lease_expires_at=@LeaseExpiresAt
            WHERE id IN @DocumentIds AND checked_out_by=@Actor AND checkout_session_id=@SessionId
            """,
            new { DocumentIds = ids, Actor = actor, SessionId = sessionId, MachineName = machineName.Trim(), Now = now, LeaseExpiresAt = leaseExpiresAt.UtcDateTime },
            cancellationToken: cancellationToken));
        var active = await connection.QueryAsync<Guid>(new CommandDefinition(
            """
            SELECT id FROM document WHERE id IN @DocumentIds AND checked_out_by=@Actor AND checkout_session_id=@SessionId
            UNION
            SELECT document_id FROM pending_archive_document
            WHERE document_id IN @DocumentIds AND actor=@Actor AND session_id=@SessionId AND expires_at>@Now
            """,
            new { DocumentIds = ids, Actor = actor, SessionId = sessionId, Now = now }, cancellationToken: cancellationToken));
        return active.ToArray();
    }

    public async Task<PdmDocument> CompleteEditWithoutChangesAsync(Guid documentId, string actor, string sha256, CancellationToken cancellationToken)
    {
        var document = await FindDocumentAsync(documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        if (document.CheckoutSessionId is null) throw new PdmConflictException("当前编辑权限没有有效会话，请重新获取权限。");
        return await CompleteEditWithoutChangesAsync(documentId, actor, document.CheckoutSessionId.Value, sha256, cancellationToken);
    }

    public async Task<PdmDocument> CompleteEditWithoutChangesAsync(Guid documentId, string actor, Guid sessionId, string sha256, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await connection.QuerySingleOrDefaultAsync<EditLockRow>(new CommandDefinition(
            "SELECT checked_out_by,checkout_session_id,row_version FROM document WHERE id=@DocumentId FOR UPDATE",
            new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("图档不存在。");
        EnsureSessionOwner(current, actor, sessionId, "结束编辑");
        var latestSha256 = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT sha256 FROM document_version WHERE document_id=@DocumentId ORDER BY created_at DESC LIMIT 1",
            new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken));
        if (string.IsNullOrWhiteSpace(latestSha256)) throw new PdmConflictException("图档尚无存档版本，必须先提交W1。");
        if (!string.Equals(latestSha256, sha256, StringComparison.OrdinalIgnoreCase)) throw new PdmConflictException("文件已经发生变更，请使用提交存档。");
        await ReleaseEditLockAsync(connection, transaction, documentId, actor, sessionId, current.RowVersion, cancellationToken);
        var updated = await FindDocumentAsync(connection, transaction, documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<PdmDocument> DiscardCheckoutAsync(Guid documentId, string actor, CancellationToken cancellationToken)
    {
        var document = await FindDocumentAsync(documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        if (document.CheckoutSessionId is null) throw new PdmConflictException("当前编辑权限没有有效会话，请重新获取权限。");
        return await DiscardCheckoutAsync(documentId, actor, document.CheckoutSessionId.Value, cancellationToken);
    }

    public async Task<PdmDocument> DiscardCheckoutAsync(Guid documentId, string actor, Guid sessionId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await connection.QuerySingleOrDefaultAsync<EditLockRow>(new CommandDefinition(
            "SELECT checked_out_by,checkout_session_id,row_version FROM document WHERE id=@DocumentId FOR UPDATE",
            new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("图档不存在。");
        EnsureSessionOwner(current, actor, sessionId, "放弃编辑");
        await ReleaseEditLockAsync(connection, transaction, documentId, actor, sessionId, current.RowVersion, cancellationToken);
        var updated = await FindDocumentAsync(connection, transaction, documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<PdmDocument> RequestCheckoutReleaseAsync(Guid documentId, string requestedBy, string reason, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE document SET checkout_release_requested_by=COALESCE(checkout_release_requested_by,@RequestedBy),checkout_release_requested_at=COALESCE(checkout_release_requested_at,@Now),
                checkout_release_request_reason=COALESCE(checkout_release_request_reason,@Reason),updated_at=@Now,row_version=row_version+1
            WHERE id=@DocumentId AND checked_out_by IS NOT NULL AND checked_out_by<>@RequestedBy
            """,
            new { DocumentId = documentId, RequestedBy = requestedBy, Reason = reason.Trim(), Now = now }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("图档当前没有可申请释放的编辑权限。");
        var result = await FindDocumentAsync(connection, transaction, documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<PdmDocument> ForceReleaseCheckoutAsync(Guid documentId, string releasedBy, string reason, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await connection.QuerySingleOrDefaultAsync<EditLockRow>(new CommandDefinition(
            "SELECT checked_out_by,checkout_session_id,row_version FROM document WHERE id=@DocumentId FOR UPDATE",
            new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("图档不存在。");
        if (string.IsNullOrWhiteSpace(current.CheckedOutBy)) throw new PdmConflictException("图档当前没有编辑权限可释放。");
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE document SET checked_out_by=NULL,checked_out_at=NULL,checkout_session_id=NULL,checkout_machine=NULL,
                checkout_last_heartbeat_at=NULL,checkout_lease_expires_at=NULL,checkout_release_requested_by=NULL,
                checkout_release_requested_at=NULL,checkout_release_request_reason=NULL,updated_at=@Now,row_version=row_version+1
            WHERE id=@DocumentId AND row_version=@RowVersion
            """,
            new { DocumentId = documentId, current.RowVersion, Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("图档编辑状态已经变化，请刷新后重试。");
        var updated = await FindDocumentAsync(connection, transaction, documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    private async Task ReleaseEditLockAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, Guid documentId, string actor, Guid sessionId, long rowVersion, CancellationToken cancellationToken)
    {
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE document SET checked_out_by=NULL,checked_out_at=NULL,checkout_session_id=NULL,checkout_machine=NULL,
                checkout_last_heartbeat_at=NULL,checkout_lease_expires_at=NULL,checkout_release_requested_by=NULL,
                checkout_release_requested_at=NULL,checkout_release_request_reason=NULL,updated_at=@Now,row_version=row_version+1
            WHERE id=@DocumentId AND checked_out_by=@Actor AND checkout_session_id=@SessionId AND row_version=@RowVersion
            """,
            new { DocumentId = documentId, Actor = actor, SessionId = sessionId, RowVersion = rowVersion, Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("图档编辑状态已经变化，请刷新后重试。");
    }

    public async Task<PdmDocument> ForceReleaseOfflineCheckoutAsync(Guid documentId, Guid? expectedSessionId, DateTimeOffset heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE document SET checked_out_by=NULL,checked_out_at=NULL,checkout_session_id=NULL,checkout_machine=NULL,
                checkout_last_heartbeat_at=NULL,checkout_lease_expires_at=NULL,checkout_release_requested_by=NULL,
                checkout_release_requested_at=NULL,checkout_release_request_reason=NULL,updated_at=@Now,row_version=row_version+1
            WHERE id=@DocumentId AND checked_out_by IS NOT NULL AND checkout_session_id <=> @ExpectedSessionId
              AND COALESCE(checkout_last_heartbeat_at,checked_out_at,updated_at)<@HeartbeatBefore
              AND (checkout_lease_expires_at IS NULL OR checkout_lease_expires_at<@Now)
            """, new { DocumentId = documentId, ExpectedSessionId = expectedSessionId, HeartbeatBefore = heartbeatBefore.UtcDateTime, Now = now.UtcDateTime },
            transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("编辑人员已恢复连接或编辑会话已变化，请刷新后重试。");
        var updated = await FindDocumentAsync(connection, transaction, documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<PdmDocument> CloseCheckoutAsync(Guid documentId, string actor, Guid sessionId, DateTimeOffset checkedOutAt, string sha256, bool draftPreserved, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await connection.QuerySingleOrDefaultAsync<EditLockRow>(new CommandDefinition(
            "SELECT checked_out_by,checkout_session_id,checked_out_at,row_version FROM document WHERE id=@DocumentId FOR UPDATE",
            new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken)) ?? throw new PdmNotFoundException("图档不存在。");
        EnsureSessionOwner(current, actor, sessionId, "自动结束编辑");
        if (current.CheckedOutAt != checkedOutAt.UtcDateTime) throw new PdmConflictException("图档已重新开始编辑，已忽略旧的关闭请求。");
        if (!draftPreserved)
        {
            var latestHash = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                "SELECT sha256 FROM document_version WHERE document_id=@DocumentId ORDER BY created_at DESC LIMIT 1",
                new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken));
            if (string.IsNullOrWhiteSpace(latestHash) || !string.Equals(latestHash, sha256, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException("本地图档有未提交修改，请先保存可恢复草稿再结束编辑。");
        }
        await ReleaseEditLockAsync(connection, transaction, documentId, actor, sessionId, current.RowVersion, cancellationToken);
        var updated = await FindDocumentAsync(connection, transaction, documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    private static void EnsureSessionOwner(EditLockRow current, string actor, Guid sessionId, string action)
    {
        if (!string.Equals(current.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase) || current.CheckoutSessionId != sessionId)
            throw new PdmConflictException($"编辑会话已经失效，不能{action}。请另存本地修改或重新获取权限。");
    }

    private sealed class EditLockRow
    {
        public string? CheckedOutBy { get; init; }
        public Guid? CheckoutSessionId { get; init; }
        public DateTime? CheckedOutAt { get; init; }
        public long RowVersion { get; init; }
    }

    public async Task<PdmDocument> CheckInAsync(Guid documentId, string actor, RevisionLabel nextRevision, CadReferenceSnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE document
            SET revision_label=@Revision,checked_out_by=NULL,checked_out_at=NULL,checkout_session_id=NULL,checkout_machine=NULL,
                checkout_last_heartbeat_at=NULL,checkout_lease_expires_at=NULL,checkout_release_requested_by=NULL,
                checkout_release_requested_at=NULL,checkout_release_request_reason=NULL,updated_at=@Now,row_version=row_version+1
            WHERE id = @DocumentId AND checked_out_by = @Actor
            """,
            new { DocumentId = documentId, Actor = actor, Revision = nextRevision.Display, Now = now },
            transaction,
            cancellationToken: cancellationToken));
        if (affected != 1)
        {
            var current = await FindDocumentAsync(connection, transaction, documentId, cancellationToken);
            throw current is null
                ? new PdmNotFoundException("图档不存在。 ")
                : new PdmConflictException("只有当前编辑人员可以提交存档。 ");
        }

        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO reference_snapshot(id, project_id, root_document_id, captured_at, captured_by, sha256, root_json)
            VALUES (@Id, @ProjectId, @RootDocumentId, @CapturedAt, @CapturedBy, @Sha256, @RootJson)
            """,
            new
            {
                Id = snapshot.SnapshotId,
                snapshot.ProjectId,
                snapshot.RootDocumentId,
                CapturedAt = snapshot.CapturedAt.UtcDateTime,
                snapshot.CapturedBy,
                snapshot.Sha256,
                RootJson = JsonSerializer.Serialize(snapshot.Root, jsonOptions)
            },
            transaction,
            cancellationToken: cancellationToken));

        var updated = await FindDocumentAsync(connection, transaction, documentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在。 ");
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<ReleasePackage> CreateReleasePackageAsync(ReleasePackage package, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await InsertReleasePackageAsync(connection, transaction, package, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return package;
    }

    internal async Task InsertReleasePackageAsync(DbConnection connection, DbTransaction transaction, ReleasePackage package, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO release_package(
                id, project_id, package_number, state, release_scope, workflow_code, workflow_version, emergency_roles_json,
                selected_bom_item_ids_json, confirmed_removed_bom_item_ids_json, related_opl_issue_ids_json, drawing_document_count, version_bindings_json, creates_manufacturing_baseline, locks_documents, whole_set_multiplier,
                electrical_drawing_files_json, release_set_selection_json, reference_snapshot_id, mechanical_bom_revision,
                electrical_bom_revision, mechanical_bom_snapshot_json, electrical_bom_snapshot_json,
                standard_bom_version_id, non_standard_bom_version_id, electrical_bom_version_id,
                standard_bom_revision, non_standard_bom_revision, standard_bom_snapshot_json, non_standard_bom_snapshot_json,
                change_number, change_reason, change_reason_selections_json,
                formal_supplement_policy_snapshotted, formal_supplement_maximum_count, formal_supplement_valid_days,
                effective_serial_from, effective_serial_to, drawing_priority, drawing_required_on, drawing_delivery_overrides_json, bom_item_delivery_overrides_json,
                published_at, published_path, publish_error, row_version, created_at)
            VALUES (
                @Id, @ProjectId, @PackageNumber, @State, @Scope, @WorkflowCode, @WorkflowVersion, @EmergencyRolesJson,
                @SelectedBomItemIds, @ConfirmedRemovedBomItemIds, @RelatedOplIssueIds, @DrawingDocumentCount, @VersionBindings, @CreatesManufacturingBaseline, @LocksDocuments, @WholeSetMultiplier,
                @ElectricalDrawingFiles, @ReleaseSetSelection, @ReferenceSnapshotId, @MechanicalBomRevision,
                @ElectricalBomRevision, @MechanicalBomSnapshot, @ElectricalBomSnapshot,
                @StandardBomVersionId, @NonStandardBomVersionId, @ElectricalBomVersionId,
                @StandardBomRevision, @NonStandardBomRevision, @StandardBomSnapshot, @NonStandardBomSnapshot,
                @ChangeNumber, @ChangeReason, @ChangeReasonSelections,
                @FormalSupplementPolicySnapshotted, @FormalSupplementMaximumCount, @FormalSupplementValidDays,
                @EffectiveSerialFrom, @EffectiveSerialTo, @DrawingPriority, @DrawingRequiredOn, @DrawingDeliveryOverrides, @BomItemDeliveryOverrides,
                @PublishedAt, @PublishedPath, @PublishError, 1, @CreatedAt)
            """,
            new
            {
                package.Id,
                package.ProjectId,
                PackageNumber = package.Number,
                State = package.State.ToString(),
                Scope = package.Scope.ToString(),
                package.WorkflowCode,
                package.WorkflowVersion,
                EmergencyRolesJson = package.EmergencyRoleCodes is null ? null : JsonSerializer.Serialize(package.EmergencyRoleCodes, jsonOptions),
                SelectedBomItemIds = JsonSerializer.Serialize(package.SelectedBomItemIds, jsonOptions),
                ConfirmedRemovedBomItemIds = JsonSerializer.Serialize(package.ConfirmedRemovedBomItemIds, jsonOptions),
                RelatedOplIssueIds = JsonSerializer.Serialize(package.RelatedOplIssueIds, jsonOptions),
                package.DrawingDocumentCount,
                VersionBindings = package.VersionBindings is null ? null : JsonSerializer.Serialize(package.VersionBindings, jsonOptions),
                ElectricalDrawingFiles = package.ElectricalDrawingFiles.Count == 0 ? null : JsonSerializer.Serialize(package.ElectricalDrawingFiles, jsonOptions),
                package.CreatesManufacturingBaseline,
                package.LocksDocuments,
                package.WholeSetMultiplier,
                ReleaseSetSelection = package.SetSelection is null ? null : JsonSerializer.Serialize(package.SetSelection, jsonOptions),
                package.ReferenceSnapshotId,
                package.MechanicalBomRevision,
                package.ElectricalBomRevision,
                MechanicalBomSnapshot = JsonSerializer.Serialize(package.MechanicalBomSnapshot, jsonOptions),
                ElectricalBomSnapshot = JsonSerializer.Serialize(package.ElectricalBomSnapshot, jsonOptions),
                package.StandardBomVersionId,
                package.NonStandardBomVersionId,
                package.ElectricalBomVersionId,
                package.StandardBomRevision,
                package.NonStandardBomRevision,
                StandardBomSnapshot = JsonSerializer.Serialize(package.StandardBomSnapshot, jsonOptions),
                NonStandardBomSnapshot = JsonSerializer.Serialize(package.NonStandardBomSnapshot, jsonOptions),
                package.ChangeNumber,
                package.ChangeReason,
                ChangeReasonSelections = JsonSerializer.Serialize(package.ChangeReasonSelections, jsonOptions),
                package.FormalSupplementPolicySnapshotted,
                package.FormalSupplementMaximumCount,
                package.FormalSupplementValidDays,
                package.EffectiveSerialFrom,
                package.EffectiveSerialTo,
                package.DrawingPriority,
                DrawingRequiredOn = package.DrawingRequiredOn?.ToString("yyyy-MM-dd"),
                DrawingDeliveryOverrides = JsonSerializer.Serialize(package.DrawingDeliveryOverrides, jsonOptions),
                BomItemDeliveryOverrides = JsonSerializer.Serialize(package.BomItemDeliveryOverrides, jsonOptions),
                PublishedAt = package.PublishedAt?.UtcDateTime,
                package.PublishedPath,
                package.PublishError,
                CreatedAt = package.CreatedAt.UtcDateTime
            },
            transaction,
            cancellationToken: cancellationToken));

        await InsertReleaseTasksAsync(connection, transaction, package, cancellationToken);
    }

    private static async Task InsertReleaseTasksAsync(DbConnection connection, DbTransaction transaction, ReleasePackage package, CancellationToken cancellationToken)
    {
        foreach (var task in package.ApprovalTasks)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO approval_task(id, release_package_id, stage, step_order, step_name, assignee, decision_by, decision_value, decision_comment, decided_at, is_emergency_substitute, emergency_reason, participants_json)
                VALUES (@Id, @ReleasePackageId, @Stage, @StepOrder, @StepName, @Assignee, @DecisionBy, @DecisionValue, @DecisionComment, @DecidedAt, @IsEmergencySubstitute, @EmergencyReason, @ParticipantsJson)
                """,
                new { task.Id, task.ReleasePackageId, Stage = task.Stage.ToString(), task.StepOrder, task.StepName, task.Assignee,
                    task.DecisionBy, DecisionValue = task.Decision?.ToString(), DecisionComment = task.Comment, DecidedAt = task.DecidedAt?.UtcDateTime,
                    task.IsEmergencySubstitute, task.EmergencyReason, ParticipantsJson = ApprovalGroupJson.Write(task.Participants) },
                transaction,
                cancellationToken: cancellationToken));
        }

    }

    public async Task<ReleasePackage> UpdateDraftReleasePackageAsync(ReleasePackage package, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE release_package
            SET reference_snapshot_id=@ReferenceSnapshotId,
                selected_bom_item_ids_json=@SelectedBomItemIds,
                confirmed_removed_bom_item_ids_json=@ConfirmedRemovedBomItemIds,
                related_opl_issue_ids_json=@RelatedOplIssueIds,
                drawing_document_count=@DrawingDocumentCount,
                version_bindings_json=@VersionBindings,
                locks_documents=@LocksDocuments,
                mechanical_bom_revision=@MechanicalBomRevision,
                electrical_bom_revision=@ElectricalBomRevision,
                mechanical_bom_snapshot_json=@MechanicalBomSnapshot,
                electrical_bom_snapshot_json=@ElectricalBomSnapshot,
                standard_bom_revision=@StandardBomRevision,
                non_standard_bom_revision=@NonStandardBomRevision,
                standard_bom_snapshot_json=@StandardBomSnapshot,
                non_standard_bom_snapshot_json=@NonStandardBomSnapshot,
                change_reason=@ChangeReason,
                change_reason_selections_json=@ChangeReasonSelections,
                formal_supplement_policy_snapshotted=@FormalSupplementPolicySnapshotted,
                formal_supplement_maximum_count=@FormalSupplementMaximumCount,
                formal_supplement_valid_days=@FormalSupplementValidDays,
                drawing_priority=@DrawingPriority,
                drawing_required_on=@DrawingRequiredOn,
                drawing_delivery_overrides_json=@DrawingDeliveryOverrides,
                bom_item_delivery_overrides_json=@BomItemDeliveryOverrides,
                whole_set_multiplier=@WholeSetMultiplier,
                release_set_selection_json=@ReleaseSetSelection,
                row_version=row_version+1
            WHERE id=@Id AND state='Draft'
                AND ((release_scope<>'PlannedOutsidePurchase' AND @ReleaseSetSelection IS NULL) OR row_version=@RowVersion)
            """,
            new
            {
                package.Id, package.RowVersion,
                package.ReferenceSnapshotId,
                SelectedBomItemIds = JsonSerializer.Serialize(package.SelectedBomItemIds, jsonOptions),
                ConfirmedRemovedBomItemIds = JsonSerializer.Serialize(package.ConfirmedRemovedBomItemIds, jsonOptions),
                RelatedOplIssueIds = JsonSerializer.Serialize(package.RelatedOplIssueIds, jsonOptions),
                package.DrawingDocumentCount,
                VersionBindings = package.VersionBindings is null ? null : JsonSerializer.Serialize(package.VersionBindings, jsonOptions),
                package.LocksDocuments,
                package.MechanicalBomRevision,
                package.ElectricalBomRevision,
                MechanicalBomSnapshot = JsonSerializer.Serialize(package.MechanicalBomSnapshot, jsonOptions),
                ElectricalBomSnapshot = JsonSerializer.Serialize(package.ElectricalBomSnapshot, jsonOptions),
                package.StandardBomRevision,
                package.NonStandardBomRevision,
                StandardBomSnapshot = JsonSerializer.Serialize(package.StandardBomSnapshot, jsonOptions),
                NonStandardBomSnapshot = JsonSerializer.Serialize(package.NonStandardBomSnapshot, jsonOptions),
                package.ChangeReason,
                ChangeReasonSelections = JsonSerializer.Serialize(package.ChangeReasonSelections, jsonOptions),
                package.FormalSupplementPolicySnapshotted,
                package.FormalSupplementMaximumCount,
                package.FormalSupplementValidDays,
                package.DrawingPriority,
                DrawingRequiredOn = package.DrawingRequiredOn?.ToString("yyyy-MM-dd"),
                DrawingDeliveryOverrides = JsonSerializer.Serialize(package.DrawingDeliveryOverrides, jsonOptions),
                BomItemDeliveryOverrides = JsonSerializer.Serialize(package.BomItemDeliveryOverrides, jsonOptions),
                package.WholeSetMultiplier,
                ReleaseSetSelection = package.SetSelection is null ? null : JsonSerializer.Serialize(package.SetSelection, jsonOptions)
            },
            cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("只有草稿发布包可以编辑，请刷新后重试。");
        return await FindReleasePackageAsync(package.Id, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
    }

    public async Task DeleteDraftReleasePackageAsync(Guid releasePackageId, CancellationToken cancellationToken,
        IReadOnlyList<ReleaseDraftRestore>? restores = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockReleaseProjectAsync(connection, transaction, releasePackageId, cancellationToken);
        var state = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT state FROM release_package WHERE id=@Id FOR UPDATE",
            new { Id = releasePackageId }, transaction, cancellationToken: cancellationToken));
        if (state is null) throw new PdmNotFoundException("发布包不存在。");
        if (!string.Equals(state, ReleasePackageState.Draft.ToString(), StringComparison.Ordinal))
            throw new PdmConflictException("只有草稿发布包可以删除，请刷新后重试。");
        if (restores is { Count: > 0 })
        {
            var package = await FindReleasePackageAsync(connection, transaction, releasePackageId, cancellationToken)
                ?? throw new PdmNotFoundException("发布包不存在。");
            foreach (var restore in restores)
                await RestoreWorkDraftAsync(connection, transaction, package, restore, cancellationToken);
        }
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM approval_task WHERE release_package_id=@Id",
            new { Id = releasePackageId }, transaction, cancellationToken: cancellationToken));
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM release_package WHERE id=@Id AND state='Draft'",
            new { Id = releasePackageId }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("发布包状态已变化，不能删除。");
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<ReleasePackage> SubmitReleasePackageAsync(Guid releasePackageId, string actor, CancellationToken cancellationToken,
        IReadOnlyList<ApprovalTask>? electricalTasks = null, ReleasePackage? expectedPackage = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockReleaseProjectAsync(connection, transaction, releasePackageId, cancellationToken);
        var packageState = await connection.QuerySingleOrDefaultAsync<ReleaseSnapshotStateRow>(new CommandDefinition(
            """
            SELECT package.state,package.row_version,package.release_scope,package.locks_documents,package.version_bindings_json,snapshot.root_json
            FROM release_package package
            LEFT JOIN reference_snapshot snapshot ON snapshot.id=package.reference_snapshot_id
            WHERE package.id=@PackageId
            FOR UPDATE
            """,
            new { PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("发布包不存在。");
        if (packageState.State is not ("Draft" or "Rejected" or "PublishFailed"))
            throw new PdmConflictException("只有草稿、已退回或发布失败的发布包可以提交。");
        if (expectedPackage is not null && (expectedPackage.Id != releasePackageId || packageState.RowVersion != expectedPackage.RowVersion))
            throw new PdmConflictException("发布草稿已变化，请刷新后核对本次发布范围。");
        var candidate = expectedPackage ?? await FindReleasePackageAsync(connection, transaction, releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        await ValidateReviewSelectionAsync(connection, transaction, candidate, cancellationToken);
        await ChangeReviewVersionsAsync(connection, transaction, candidate, actor, true, cancellationToken);
        var documentIds = string.IsNullOrWhiteSpace(packageState.RootJson) ? [] : DeserializeDocumentIds(packageState.RootJson);
        var bindings = packageState.VersionBindingsJson is null ? null : JsonSerializer.Deserialize<ReleaseVersionBinding[]>(packageState.VersionBindingsJson, jsonOptions);
        if (bindings is not null) documentIds = bindings.Where(item => item.Publish && item.RequiresPromotion).Select(item => item.DocumentId).ToArray();
        if (packageState.LocksDocuments && bindings is null && string.IsNullOrWhiteSpace(packageState.RootJson))
            throw new PdmConflictException("正式发布包缺少引用树快照，不能提交审批。");
        if (packageState.LocksDocuments && documentIds.Length == 0 && bindings is null) throw new PdmConflictException("发布包引用快照中没有可审批图档。");
        var blocked = packageState.LocksDocuments ? await connection.QuerySingleOrDefaultAsync<DocumentApprovalBlockRow>(new CommandDefinition(
            """
            SELECT drawing_number,checked_out_by,lifecycle_state
            FROM document
            WHERE id IN @DocumentIds AND (checked_out_by IS NOT NULL OR lifecycle_state='Obsolete')
            LIMIT 1
            FOR UPDATE
            """,
            new { DocumentIds = documentIds }, transaction, cancellationToken: cancellationToken)) : null;
        if (blocked is not null)
        {
            if (blocked.LifecycleState == DocumentLifecycleState.Obsolete.ToString())
                throw new PdmConflictException($"图档{blocked.DrawingNumber}已作废，不能提交审批。");
            throw new PdmConflictException($"图档{blocked.DrawingNumber}正在由{blocked.CheckedOutBy}编辑，不能提交审批。");
        }
        foreach (var binding in bindings?.Where(item => item.Publish && item.RequiresPromotion) ?? [])
        {
            var latest = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
                "SELECT id FROM document_version WHERE document_id=@DocumentId ORDER BY created_at DESC LIMIT 1", binding, transaction, cancellationToken: cancellationToken));
            if (latest != binding.VersionId) throw new PdmConflictException("发布绑定的源版本已变化，请刷新草稿后重新核对。");
        }

        if (candidate.Scope == ReleaseScope.PlannedOutsidePurchase)
        {
            // 送审时按实际明细选择路由。审批中的任务不被设置更新或其他草稿影响。
            if (candidate.ApprovalTasks.Count < 2 || expectedPackage is null)
                throw new PdmConflictException("计划外购买审批节点未就绪，请重新提交。");
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE release_package SET workflow_code=@WorkflowCode,workflow_version=@WorkflowVersion,
                    emergency_roles_json=@EmergencyRoles WHERE id=@Id;
                DELETE FROM approval_task WHERE release_package_id=@Id;
                """, new { candidate.Id, candidate.WorkflowCode, candidate.WorkflowVersion,
                    EmergencyRoles = JsonSerializer.Serialize(candidate.EmergencyRoleCodes ?? [], jsonOptions) },
                transaction, cancellationToken: cancellationToken));
            await InsertReleaseTasksAsync(connection, transaction, candidate, cancellationToken);
        }
        else if (electricalTasks is { Count: > 0 })
        {
            // 和审批状态、自检签字同事务提交。保留原任务 ID，任一候选人签字均锁定同一条审批任务。
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE approval_task SET decision_by=NULL,decision_value=NULL,decision_comment=NULL,decided_at=NULL,
                    is_emergency_substitute=0,emergency_reason=NULL,
                    assignee=@Assignee,participants_json=@Participants
                WHERE release_package_id=@PackageId AND id=@Id
                """,
                electricalTasks.Select(task => new { PackageId = releasePackageId, task.Id,
                    task.Assignee, Participants = ApprovalGroupJson.Write(task.Participants) }),
                transaction, cancellationToken: cancellationToken));
        }
        else
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE approval_task SET decision_by=NULL,decision_value=NULL,decision_comment=NULL,decided_at=NULL,is_emergency_substitute=0,emergency_reason=NULL,participants_json=JSON_SET(participants_json,'$.Signatures',JSON_ARRAY()) WHERE release_package_id=@PackageId",
                new { PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken));
        if (!string.Equals(packageState.ReleaseScope, ReleaseScope.LegacyCombined.ToString(), StringComparison.Ordinal))
        {
            var selfCheckTaskId = await connection.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT id FROM approval_task WHERE release_package_id=@PackageId ORDER BY step_order LIMIT 1",
                new { PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken));
            var submittedAt = timeProvider.GetUtcNow().UtcDateTime;
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE approval_task SET decision_by=@Actor,decision_value='Approved',decision_comment='提交人自检',decided_at=@Now WHERE id=@TaskId",
                new { Actor = actor, Now = submittedAt, TaskId = selfCheckTaskId }, transaction, cancellationToken: cancellationToken));
            await SkipSubmitterStepsAsync(connection, transaction, candidate, selfCheckTaskId, submittedAt, cancellationToken, actor);
        }
        var pendingTaskCount = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM approval_task WHERE release_package_id=@PackageId AND decision_value IS NULL",
            new { PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken));
        var submittedState = pendingTaskCount <= 1 ? ReleasePackageState.Approval : ReleasePackageState.ProcessReview;
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE release_package SET state=@State,published_at=NULL,published_path=NULL,publish_error=NULL,row_version=row_version+1 WHERE id=@PackageId",
            new { State = submittedState.ToString(), PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken));
        if (packageState.LocksDocuments)
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE document SET lifecycle_state='InReview',updated_at=@Now,row_version=row_version+1 WHERE id IN @DocumentIds",
                new { DocumentIds = documentIds, Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));
        var package = await FindReleasePackageAsync(connection, transaction, releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        await transaction.CommitAsync(cancellationToken);
        return package;
    }

    private static async Task SkipSubmitterStepsAsync(MySqlConnection connection, MySqlTransaction transaction,
        ReleasePackage package, Guid completedId, DateTime at, CancellationToken ct, string? submitting = null)
    {
        var ids = ReleaseApprovalRouting.SkipsAfter(package, completedId, submitting);
        if (ids.Count == 0) return;
        var count = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE approval_task SET decision_by=NULL,decision_value='Approved',decision_comment=@Reason,decided_at=@At
            WHERE release_package_id=@PackageId AND id IN @Ids AND decision_value IS NULL
            """, new { PackageId = package.Id, Ids = ids, Reason = ApprovalTask.SubmitterSkipReason, At = at },
            transaction, cancellationToken: ct));
        if (count != ids.Count) throw new PdmConflictException("审批节点已变化，请刷新发布单后重试。");
    }

    public async Task<ReleasePackage> WithdrawReleasePackageAsync(Guid releasePackageId, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockReleaseProjectAsync(connection, transaction, releasePackageId, cancellationToken);
        var packageState = await connection.QuerySingleOrDefaultAsync<ReleaseSnapshotStateRow>(new CommandDefinition(
            """
            SELECT package.state,package.release_scope,package.locks_documents,package.version_bindings_json,snapshot.root_json
            FROM release_package package
            LEFT JOIN reference_snapshot snapshot ON snapshot.id=package.reference_snapshot_id
            WHERE package.id=@PackageId
            FOR UPDATE
            """,
            new { PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("发布包不存在。");
        if (packageState.State is not ("ProcessReview" or "Approval" or "Rejected" or "PublishFailed"))
            throw new PdmConflictException("只有审批中、已退回或发布失败的发布包可以退回草稿。");
        if (packageState.State == "PublishFailed" && await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS(SELECT 1 FROM document_version WHERE release_package_id=@PackageId AND version_status='Released')",
                new { PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken)))
            throw new PdmConflictException("此发布包已生成正式图档，请先核对发布结果，不能退回草稿。");
        var documentIds = string.IsNullOrWhiteSpace(packageState.RootJson) ? [] : DeserializeDocumentIds(packageState.RootJson);
        if (packageState.VersionBindingsJson is not null) documentIds = (JsonSerializer.Deserialize<ReleaseVersionBinding[]>(packageState.VersionBindingsJson, jsonOptions) ?? []).Where(item => item.Publish && item.RequiresPromotion).Select(item => item.DocumentId).ToArray();
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE approval_task SET decision_by=NULL,decision_value=NULL,decision_comment=NULL,decided_at=NULL,is_emergency_substitute=0,emergency_reason=NULL,participants_json=JSON_SET(participants_json,'$.Signatures',JSON_ARRAY()) WHERE release_package_id=@PackageId",
            new { PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE release_package SET state='Draft',published_at=NULL,published_path=NULL,publish_error=NULL,preview_state='None',preview_error=NULL,preview_attempts=0,preview_updated_at=NULL,row_version=row_version+1 WHERE id=@PackageId",
            new { PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken));
        if (packageState.LocksDocuments && documentIds.Length > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE document SET lifecycle_state='Work',updated_at=@Now,row_version=row_version+1 WHERE id IN @DocumentIds AND lifecycle_state='InReview'",
                new { DocumentIds = documentIds, Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));
        }
        var package = await FindReleasePackageAsync(connection, transaction, releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        await ChangeReviewVersionsAsync(connection, transaction, package, actor, false, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return package;
    }

    public async Task<ReleasePackage> DecideApprovalAsync(Guid taskId, string actor, ApprovalDecision decision, string? comment, bool emergencySubstitute, string? emergencyReason, CancellationToken cancellationToken, string? businessNote = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockReleaseProjectAsync(connection, transaction, taskId, cancellationToken, task: true);
        var row = await connection.QuerySingleOrDefaultAsync<ApprovalDecisionRow>(new CommandDefinition(
            """
            SELECT t.id, t.release_package_id, t.stage, t.step_order, t.assignee, t.participants_json, t.decision_value, p.state AS package_state, p.locks_documents
            FROM approval_task t
            INNER JOIN release_package p ON p.id = t.release_package_id
            WHERE t.id = @TaskId
            FOR UPDATE
            """,
            new { TaskId = taskId },
            transaction,
            cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("审批任务不存在。 ");

        if (row.DecisionValue is not null)
        {
            throw new PdmConflictException("审批任务已经处理。 ");
        }

        var participants = ApprovalGroupJson.Read(row.ParticipantsJson);
        if (emergencySubstitute && participants?.ElectricalApproval is not null)
            throw new UnauthorizedAccessException("电气互审流程不允许代批。");
        if (participants is null && !emergencySubstitute && !string.Equals(row.Assignee, actor, StringComparison.OrdinalIgnoreCase))
        {
            throw new PdmRuleException("只能处理分配给自己的审批任务。 ");
        }

        var currentTaskId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM approval_task WHERE release_package_id=@PackageId AND decision_value IS NULL ORDER BY step_order LIMIT 1",
            new { PackageId = row.ReleasePackageId }, transaction, cancellationToken: cancellationToken));
        if (currentTaskId != taskId || row.PackageState is not ("ProcessReview" or "Approval"))
        {
            throw new PdmConflictException("当前发布包尚未到达该审批节点。 ");
        }

        ReleasePackage? reviewPackage = null;
        if (decision == ApprovalDecision.Approved)
        {
            reviewPackage = await FindReleasePackageAsync(connection, transaction, row.ReleasePackageId, cancellationToken)
                ?? throw new PdmNotFoundException("发布包不存在。");
            ReleaseDrawingReviewService.RequireComplete(reviewPackage, reviewPackage.ApprovalTasks.Single(task => task.Id == taskId), actor);
        }
        var signedAt = timeProvider.GetUtcNow();
        var now = signedAt.UtcDateTime;
        var signed = ApprovalNodeRules.Sign(participants, actor, decision, comment, signedAt, emergencySubstitute, out var waiting, businessNote);
        if (signed is not null)
            await connection.ExecuteAsync(new CommandDefinition("UPDATE approval_task SET participants_json=@Json WHERE id=@TaskId",
                new { Json = ApprovalGroupJson.Write(signed), TaskId = taskId }, transaction, cancellationToken: cancellationToken));
        if (waiting)
        {
            var pending = await FindReleasePackageAsync(connection, transaction, row.ReleasePackageId, cancellationToken)
                ?? throw new PdmNotFoundException("发布包不存在。");
            await transaction.CommitAsync(cancellationToken);
            return pending;
        }
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE approval_task
            SET decision_by = @Actor, decision_value = @Decision, decision_comment = @Comment, decided_at = @Now,
                is_emergency_substitute = @EmergencySubstitute, emergency_reason = @EmergencyReason
            WHERE id = @TaskId
            """,
            new { TaskId = taskId, Actor = actor, Decision = decision.ToString(), Comment = comment, Now = now, EmergencySubstitute = emergencySubstitute, EmergencyReason = emergencyReason },
            transaction,
            cancellationToken: cancellationToken));

        if (reviewPackage is not null)
            await SkipSubmitterStepsAsync(connection, transaction, reviewPackage, taskId, now, cancellationToken);
        var remainingTaskCount = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM approval_task WHERE release_package_id=@PackageId AND decision_value IS NULL",
            new { PackageId = row.ReleasePackageId }, transaction, cancellationToken: cancellationToken));
        var nextState = decision == ApprovalDecision.Rejected
            ? ReleasePackageState.Rejected
            : remainingTaskCount == 0 ? ReleasePackageState.Publishing
            : remainingTaskCount == 1 ? ReleasePackageState.Approval
            : ReleasePackageState.ProcessReview;
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE release_package SET state = @State, row_version = row_version + 1 WHERE id = @PackageId",
            new { State = nextState.ToString(), PackageId = row.ReleasePackageId },
            transaction,
            cancellationToken: cancellationToken));

        if (nextState == ReleasePackageState.Rejected)
        {
            var rootJson = row.LocksDocuments ? await connection.QuerySingleAsync<string>(new CommandDefinition(
                "SELECT snapshot.root_json FROM release_package package INNER JOIN reference_snapshot snapshot ON snapshot.id=package.reference_snapshot_id WHERE package.id=@PackageId",
                new { PackageId = row.ReleasePackageId }, transaction, cancellationToken: cancellationToken)) : null;
            var documentIds = rootJson is null ? [] : DeserializeDocumentIds(rootJson);
            var bindingsJson = await connection.QuerySingleAsync<string?>(new CommandDefinition(
                "SELECT version_bindings_json FROM release_package WHERE id=@PackageId", new { PackageId = row.ReleasePackageId }, transaction, cancellationToken: cancellationToken));
            if (bindingsJson is not null) documentIds = (JsonSerializer.Deserialize<ReleaseVersionBinding[]>(bindingsJson, jsonOptions) ?? [])
                .Where(item => item.Publish && item.RequiresPromotion).Select(item => item.DocumentId).ToArray();
            if (documentIds.Length > 0)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE document SET lifecycle_state='Work',updated_at=@Now,row_version=row_version+1 WHERE id IN @DocumentIds AND lifecycle_state='InReview'",
                    new { DocumentIds = documentIds, Now = now }, transaction, cancellationToken: cancellationToken));
            }
        }

        if (nextState == ReleasePackageState.Publishing)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO integration_outbox(id, event_type, aggregate_type, aggregate_id, payload_json, occurred_at, retry_count)
                VALUES (@Id, 'ReleasePackageApproved', 'ReleasePackage', @AggregateId, @PayloadJson, @OccurredAt, 0)
                """,
                new
                {
                    Id = Guid.NewGuid(),
                    AggregateId = row.ReleasePackageId.ToString(),
                    PayloadJson = JsonSerializer.Serialize(new { ReleasePackageId = row.ReleasePackageId }, jsonOptions),
                    OccurredAt = now
                },
                transaction,
                cancellationToken: cancellationToken));
        }

        var package = await FindReleasePackageAsync(connection, transaction, row.ReleasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。 ");
        if (nextState == ReleasePackageState.Rejected)
            await ChangeReviewVersionsAsync(connection, transaction, package, actor, false, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return package;
    }

    public async Task<ReleasePackage> TransferApprovalAsync(Guid taskId, string expectedAssignee, string targetUsername, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<ApprovalDecisionRow>(new CommandDefinition(
            """
            SELECT t.id, t.release_package_id, t.stage, t.step_order, t.assignee, t.participants_json, t.decision_value, p.state AS package_state, p.locks_documents
            FROM approval_task t
            INNER JOIN release_package p ON p.id = t.release_package_id
            WHERE t.id = @TaskId
            FOR UPDATE
            """,
            new { TaskId = taskId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("审批任务不存在。 ");
        var currentTaskId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM approval_task WHERE release_package_id=@PackageId AND decision_value IS NULL ORDER BY step_order LIMIT 1",
            new { PackageId = row.ReleasePackageId }, transaction, cancellationToken: cancellationToken));
        if (row.DecisionValue is not null || currentTaskId != taskId || row.PackageState is not ("ProcessReview" or "Approval"))
            throw new PdmConflictException("当前发布包尚未到达该审批节点。 ");
        if (ApprovalGroupJson.Read(row.ParticipantsJson)?.ElectricalApproval is not null) throw new PdmRuleException("电气互审流程不允许转交。");
        if (!string.Equals(row.Assignee, expectedAssignee, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("审批任务已转交给其他用户，请刷新后重试。 ");

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE approval_task SET assignee=@TargetUsername,participants_json=JSON_SET(participants_json,'$.Members',JSON_ARRAY(@TargetUsername)) WHERE id=@TaskId",
            new { TaskId = taskId, TargetUsername = targetUsername }, transaction, cancellationToken: cancellationToken));
        var package = await FindReleasePackageAsync(connection, transaction, row.ReleasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。 ");
        await transaction.CommitAsync(cancellationToken);
        return package;
    }

    public async Task<PdmDocument> ObsoleteDocumentAsync(Guid documentId, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var document = await FindDocumentAsync(connection, transaction, documentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在。");
        if (document.CheckedOutBy is not null) throw new PdmConflictException("图档正在编辑，不能作废。");
        if (document.State == DocumentLifecycleState.InReview) throw new PdmConflictException("图档正在审批，不能作废。");
        if (document.State != DocumentLifecycleState.Obsolete)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE document SET lifecycle_state='Obsolete',updated_at=@Now,row_version=row_version+1 WHERE id=@DocumentId",
                new { DocumentId = documentId, Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));
        }
        var obsolete = await FindDocumentAsync(connection, transaction, documentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在。");
        await transaction.CommitAsync(cancellationToken);
        return obsolete;
    }

    private Guid[] DeserializeDocumentIds(string rootJson)
    {
        var root = JsonSerializer.Deserialize<DocumentReferenceNode>(rootJson, jsonOptions)
            ?? throw new InvalidDataException("引用树快照损坏。");
        return EnumerateDocumentIds(root).Distinct().ToArray();
    }

    public Task MarkPublishedAsync(Guid releasePackageId, string publishedPath, DateTimeOffset publishedAt, CancellationToken cancellationToken) =>
        RetryPublishTransactionAsync(() => MarkPublishedOnceAsync(releasePackageId, publishedPath, publishedAt, cancellationToken), cancellationToken);

    private async Task<bool> MarkPublishedOnceAsync(Guid releasePackageId, string publishedPath, DateTimeOffset publishedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockReleaseProjectAsync(connection, transaction, releasePackageId, cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE release_package
            SET state = @State, published_at = @PublishedAt, published_path = @PublishedPath, publish_error = NULL,
                enables_historical_bom_sync = 1, row_version = row_version + 1
            WHERE id = @PackageId AND state = @ExpectedState
            """,
            new
            {
                State = ReleasePackageState.Published.ToString(),
                PublishedAt = publishedAt.UtcDateTime,
                PublishedPath = publishedPath,
                PackageId = releasePackageId,
                ExpectedState = ReleasePackageState.Publishing.ToString()
            },
            transaction,
            cancellationToken: cancellationToken));
        if (affected != 1)
        {
            throw new PdmConflictException("发布包状态已变化，不能标记为已发布。 ");
        }
        var package = await FindReleasePackageAsync(connection, transaction, releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        var versionIds = PdmWorkflowService.ReviewVersions(package).Keys.ToArray();
        if (versionIds.Length > 0)
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE bom_version SET state='Released',updated_at=@PublishedAt,released_at=@PublishedAt,row_version=row_version+1 WHERE id IN @VersionIds AND state='InReview'",
                new { VersionIds = versionIds, PublishedAt = publishedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        if (package.Scope is not (ReleaseScope.ElectricalDrawing or ReleaseScope.PlannedOutsidePurchase))
            await SyncPublishedWearPartsAsync(connection, transaction, package, cancellationToken);
        var eventType = package.Scope switch
        {
            ReleaseScope.ElectricalDrawing => "ElectricalDrawingReleased",
            ReleaseScope.PlannedOutsidePurchase => "OutsidePurchaseReleased",
            ReleaseScope.StandardLongLead or ReleaseScope.NonStandardLongLead or ReleaseScope.ElectricalLongLead => "LongLeadBomReleased",
            _ => "BomStreamReleased"
        };
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO integration_outbox(id,event_type,aggregate_type,aggregate_id,payload_json,occurred_at,retry_count)
            VALUES(@Id,@EventType,'ReleasePackage',@AggregateId,@PayloadJson,@OccurredAt,0)
            """,
            new
            {
                Id = Guid.NewGuid(),
                EventType = eventType,
                AggregateId = releasePackageId.ToString(),
                PayloadJson = JsonSerializer.Serialize(new
                {
                    ReleasePackageId = releasePackageId,
                    package.ProjectId,
                    Scope = package.Scope.ToString(),
                    package.ChangeNumber,
                    package.StandardBomRevision,
                    package.SelectedBomItemIds,
                    PublishedPath = publishedPath
                }, jsonOptions),
                OccurredAt = publishedAt.UtcDateTime
            }, transaction, cancellationToken: cancellationToken));
        await EnqueueU9BomReleaseReadyAsync(connection, transaction, package, publishedAt, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public Task<ReleasePackage> ResumeFailedReleasePreviewAsync(ReleasePackage approved, DateTimeOffset queuedAt, CancellationToken cancellationToken) =>
        RetryPublishTransactionAsync(() => ResumeFailedReleasePreviewOnceAsync(approved, queuedAt, cancellationToken), cancellationToken);

    private async Task<ReleasePackage> ResumeFailedReleasePreviewOnceAsync(ReleasePackage approved, DateTimeOffset queuedAt, CancellationToken ct)
    {
        if (!approved.CanResumePreviewRetry) throw new PdmConflictException("发布包缺少完整审批或冻结转图来源。");
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await LockReleaseProjectAsync(connection, transaction, approved.Id, ct);
        // Lock this project’s package rows in a common order. The retry must not race a
        // withdrawal, duplicate retry or the publication of a competing package.
        var packages = await connection.QueryAsync<ReleasePackageRow>(new CommandDefinition(
            """
            SELECT id, row_version, state, release_scope, published_at,
                (SELECT snapshot.root_document_id FROM reference_snapshot snapshot
                 WHERE snapshot.id=package.reference_snapshot_id AND JSON_TYPE(JSON_EXTRACT(snapshot.root_json, '$.documentId'))='STRING') AS ScopeRootDocumentId
            FROM release_package package WHERE project_id=@ProjectId ORDER BY id FOR UPDATE
            """, new { approved.ProjectId }, transaction, cancellationToken: ct));
        var current = packages.SingleOrDefault(package => package.Id == approved.Id);
        if (current?.State != "PublishFailed" || current.RowVersion != approved.RowVersion)
            throw new PdmConflictException("发布包状态已变化，请刷新后重试。");
        if (packages.Any(other => other.Id != approved.Id && ReleasePreviewPolicy.ConflictsWithFailedRetry(approved,
                Enum.Parse<ReleaseScope>(other.ReleaseScope), Enum.Parse<ReleasePackageState>(other.State), other.ScopeRootDocumentId,
                other.PublishedAt is { } published ? new DateTimeOffset(DateTime.SpecifyKind(published, DateTimeKind.Utc)) : null)))
            throw new PdmConflictException("同一BOM发布范围有其他在途发布包或更新的正式发布，请核对后再试。");
        await ValidateReviewSelectionAsync(connection, transaction, approved, ct);
        var changed = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE release_package
            SET state='Publishing', publish_error=NULL, preview_state='Pending', preview_error=NULL, preview_attempts=0,
                preview_updated_at=@QueuedAt, row_version=row_version+1
            WHERE id=@Id AND row_version=@RowVersion AND state='PublishFailed' AND published_at IS NULL
                AND EXISTS (SELECT 1 FROM approval_task WHERE release_package_id=@Id)
                AND NOT EXISTS (SELECT 1 FROM approval_task WHERE release_package_id=@Id
                    AND (decision_value IS NULL OR decision_value<>'Approved' OR decided_at IS NULL))
            """, new { approved.Id, approved.RowVersion, QueuedAt = queuedAt.UtcDateTime }, transaction, cancellationToken: ct));
        if (changed != 1) throw new PdmConflictException("发布包状态已变化，请刷新后重试。");
        var updated = await FindReleasePackageAsync(connection, transaction, approved.Id, ct)
            ?? throw new PdmNotFoundException("发布包不存在。");
        await transaction.CommitAsync(ct);
        return updated;
    }

    public async Task QueueElectricalDrawingReleaseRetryAsync(Guid packageId, long rowVersion, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE release_package p SET state='Publishing',publish_error=NULL,row_version=row_version+1
            WHERE p.id=@packageId AND p.row_version=@rowVersion AND p.release_scope='ElectricalDrawing'
                AND p.state='PublishFailed' AND p.published_at IS NULL
                AND 2=(SELECT COUNT(*) FROM approval_task t WHERE t.release_package_id=p.id AND t.decision_value='Approved')
            """, new { packageId, rowVersion }, cancellationToken: ct));
        if (affected != 1) throw new PdmConflictException("发布包状态已变化，请刷新后重试。");
    }

    public async Task MarkPublishFailedAsync(Guid releasePackageId, string error, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE release_package SET state=@State, publish_error=@Error,
                preview_error=IF(preview_state IN ('Pending','WaitingForServer','Running'),
                    '本次发布已失败，后台转图已停止。请查看实际失败环节。',preview_error),
                preview_updated_at=IF(preview_state IN ('Pending','WaitingForServer','Running'),@Now,preview_updated_at),
                preview_state=IF(preview_state IN ('Pending','WaitingForServer','Running'),'Failed',preview_state),
                row_version=row_version+1
            WHERE id=@PackageId AND state=@ExpectedState
            """,
            new
            {
                State = ReleasePackageState.PublishFailed.ToString(),
                PackageId = releasePackageId,
                ExpectedState = ReleasePackageState.Publishing.ToString(),
                Now = timeProvider.GetUtcNow().UtcDateTime,
                Error = error.Length <= 2000 ? error : error[..2000]
            },
            transaction,
            cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO integration_outbox(id, event_type, aggregate_type, aggregate_id, payload_json, occurred_at, retry_count, last_error)
            VALUES (@Id, 'ReleasePackagePublishFailed', 'ReleasePackage', @AggregateId, @PayloadJson, @OccurredAt, 0, @Error)
            """,
            new
            {
                Id = Guid.NewGuid(),
                AggregateId = releasePackageId.ToString(),
                PayloadJson = JsonSerializer.Serialize(new { ReleasePackageId = releasePackageId }, jsonOptions),
                OccurredAt = timeProvider.GetUtcNow().UtcDateTime,
                Error = error.Length <= 2000 ? error : error[..2000]
            },
            transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    public Task CreateUserAsync(UserAccount user, CancellationToken cancellationToken) => InsertUserAsync(user, null, cancellationToken);

    public Task CreateManagedAccountAsync(UserAccount user, ManagedUserEditActor actor, CancellationToken cancellationToken) =>
        InsertUserAsync(user, actor, cancellationToken);

    private async Task InsertUserAsync(UserAccount user, ManagedUserEditActor? actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = actor is null ? await connection.BeginTransactionAsync(cancellationToken)
            : await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (actor is not null)
        {
            var (settings, accounts) = await ReadUserAdministrationStateAsync(connection, transaction, cancellationToken);
            new ManagedAccountAccess(settings, accounts, actor.Username, actor.CompanyId).RequireSave(null, user, actor.Scope);
        }
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO pdm_user(id,username,display_name,password_hash,role,assigned_role_code,company_id,cross_company_view,is_active,token_version,row_version,created_at,initial_password_change_required)
            VALUES (@Id,@Username,@DisplayName,@PasswordHash,@Role,@RoleCode,@CompanyId,@CrossCompanyView,@IsActive,@TokenVersion,1,@CreatedAt,@InitialPasswordChangeRequired)
            """,
            new
            {
                user.Id,
                user.Username,
                user.DisplayName,
                user.PasswordHash,
                Role = user.Role.ToString(),
                RoleCode = user.EffectiveRoleCode,
                user.CompanyId,
                user.CrossCompanyView,
                user.IsActive,
                user.TokenVersion,
                user.InitialPasswordChangeRequired,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime
            },
            transaction,
            cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO pdm_user_role(user_id,role_code,is_primary,created_at) VALUES(@UserId,@RoleCode,@IsPrimary,@CreatedAt)",
            user.EffectiveRoleCodes.Select((roleCode, index) => new
            {
                UserId = user.Id,
                RoleCode = roleCode,
                IsPrimary = index == 0,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime
            }), transaction, cancellationToken: cancellationToken));
        if (actor?.Scope is { } scope)
            await WriteUserCompanyScopeAsync(connection, transaction, user.Username, scope, actor.Username, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<UserAccount> UpdateUserAsync(string username, string displayName, UserRole role, string roleCode, IReadOnlyList<string> roleCodes, bool isActive, CancellationToken cancellationToken, ManagedUserEditActor? editActor = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = editActor is null
            ? await connection.BeginTransactionAsync(cancellationToken)
            : await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var writeScope = false;
        if (editActor is not null)
        {
            var (settings, accounts) = await ReadUserAdministrationStateAsync(connection, transaction, cancellationToken);
            var previousScope = editActor.Scope is null ? null : await ReadUserCompanyAccessIdsAsync(connection, transaction,
                ManagedAccountAccess.FindTarget(accounts, username).Id, cancellationToken);
            writeScope = UserAccountAdministration.RequireEdit(settings, accounts, editActor, username, role, roleCode, roleCodes, isActive, previousScope);
        }
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE pdm_user SET display_name=@DisplayName,role=@Role,assigned_role_code=@RoleCode,is_active=@IsActive,token_version=token_version+1,row_version=row_version+1 WHERE username=@Username",
            new { Username = username, DisplayName = displayName, Role = role.ToString(), RoleCode = roleCode, IsActive = isActive },
            transaction,
            cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmNotFoundException("用户不存在。");
        var userId = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT id FROM pdm_user WHERE username=@Username", new { Username = username }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM pdm_user_role WHERE user_id=@UserId", new { UserId = userId }, transaction, cancellationToken: cancellationToken));
        var normalizedRoles = roleCodes.Prepend(roleCode).Where(code => !string.IsNullOrWhiteSpace(code)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO pdm_user_role(user_id,role_code,is_primary,created_at) VALUES(@UserId,@RoleCode,@IsPrimary,@CreatedAt)",
            normalizedRoles.Select((code, index) => new { UserId = userId, RoleCode = code, IsPrimary = index == 0, CreatedAt = timeProvider.GetUtcNow().UtcDateTime }),
            transaction, cancellationToken: cancellationToken));
        if (writeScope && editActor?.Scope is { } scope)
            await WriteUserCompanyScopeAsync(connection, transaction, username, scope, editActor.Username, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await FindUserAsync(username, cancellationToken) ?? throw new PdmNotFoundException("用户不存在。");
    }

    public async Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        var parameters = AuditParameters(entry);

        async Task InsertAsync()
        {
            await using var connection = await OpenAsync(cancellationToken);
            await InsertAuditAsync(connection, null, parameters, cancellationToken);
        }

        try
        {
            await InsertAsync();
        }
        catch (MySqlException first) when (retryTransientAuditWrites && !cancellationToken.IsCancellationRequested
            && System.Transactions.Transaction.Current is null && IsTransientMySqlWriteFailure(first))
        {
            // An autocommit can succeed before its acknowledgement reaches the
            // client. Reuse the exact event and its primary key on a fresh connection.
            cancellationToken.ThrowIfCancellationRequested();
            try { await InsertAsync(); }
            catch (MySqlException retry) when (!cancellationToken.IsCancellationRequested &&
                (retry.Number == 1062 || IsTransientMySqlWriteFailure(retry)))
            {
                // Audit columns normally use case/accent-insensitive collations.
                // Only the immutable original event is evidence of success.
                await using var connection = await OpenAsync(cancellationToken);
                var confirmed = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    """
                    SELECT EXISTS(SELECT 1 FROM audit_entry
                        WHERE id=@Id AND occurred_at=@OccurredAt
                          AND CAST(actor AS BINARY)=CAST(@Actor AS BINARY)
                          AND CAST(action_name AS BINARY)=CAST(@Action AS BINARY)
                          AND CAST(entity_type AS BINARY)=CAST(@EntityType AS BINARY)
                          AND CAST(entity_id AS BINARY)=CAST(@EntityId AS BINARY)
                          AND detail_json=CAST(@DetailJson AS JSON))
                    """, parameters, cancellationToken: cancellationToken));
                if (confirmed != 1) throw;
            }
        }
    }

    private object AuditParameters(AuditEntry entry) => new
    {
        entry.Id,
        OccurredAt = entry.OccurredAt.UtcDateTime,
        entry.Actor,
        entry.Action,
        entry.EntityType,
        entry.EntityId,
        DetailJson = entry.RelatedProjectNoteId is Guid relatedProjectNoteId
            ? JsonSerializer.Serialize(new { detail = entry.Detail, projectId = entry.ProjectScopeId, relatedProjectNoteId }, jsonOptions)
            : entry.ProjectScopeId is Guid projectId
            ? JsonSerializer.Serialize(new { detail = entry.Detail, projectId }, jsonOptions)
            : JsonSerializer.Serialize(new { detail = entry.Detail }, jsonOptions)
    };

    internal static Task InsertAuditAsync(DbConnection connection, DbTransaction? transaction, object parameters, CancellationToken cancellationToken) =>
        connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO audit_entry(id, occurred_at, actor, action_name, entity_type, entity_id, detail_json)
            VALUES (@Id, @OccurredAt, @Actor, @Action, @EntityType, @EntityId, @DetailJson)
            """, parameters, transaction, cancellationToken: cancellationToken));

    private static bool IsTransientMySqlWriteFailure(MySqlException error) =>
        error.IsTransient || error.ErrorCode == MySqlErrorCode.CommandTimeoutExpired
        || error.Number is 2006 or 2013 or 2055
        || error.Number == 0 && error.InnerException is IOException or System.Net.Sockets.SocketException;

    private sealed class ApprovalDecisionRow
    {
        public string? ParticipantsJson { get; init; }
        public Guid Id { get; init; }
        public Guid ReleasePackageId { get; init; }
        public string Stage { get; init; } = string.Empty;
        public int StepOrder { get; init; }
        public string Assignee { get; init; } = string.Empty;
        public string? DecisionValue { get; init; }
        public string PackageState { get; init; } = string.Empty;
        public bool LocksDocuments { get; init; }
    }

    private sealed class ReleaseSnapshotStateRow
    {
        public long RowVersion { get; init; }
        public string State { get; init; } = string.Empty;
        public string ReleaseScope { get; init; } = Upton.Pdm.Domain.ReleaseScope.LegacyCombined.ToString();
        public bool LocksDocuments { get; init; }
        public string? VersionBindingsJson { get; init; }
        public string? RootJson { get; init; }
    }

    private sealed class DocumentApprovalBlockRow
    {
        public string DrawingNumber { get; init; } = string.Empty;
        public string? CheckedOutBy { get; init; }
        public string LifecycleState { get; init; } = string.Empty;
    }
}
