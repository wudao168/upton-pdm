using System.Data.Common;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    public async Task<IReadOnlyDictionary<Guid, string>> PublishedDocumentRevisionsAsync(IReadOnlyCollection<Guid> documentIds, IReadOnlyCollection<Guid> packageIds, CancellationToken ct)
    {
        if (documentIds.Count == 0 || packageIds.Count == 0) return new Dictionary<Guid, string>();
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<(Guid DocumentId, string Label)>(new CommandDefinition(
            "SELECT document_id,revision_label FROM document_version WHERE document_id IN @DocumentIds AND version_status='Released' AND release_package_id IN @PackageIds",
            new { DocumentIds = documentIds, PackageIds = packageIds }, cancellationToken: ct));
        return rows.GroupBy(row => row.DocumentId).ToDictionary(group => group.Key,
            group => group.Select(row => RevisionLabel.Parse(row.Label)).MaxBy(revision => revision.BaseRevision).Display);
    }

    public async Task<IReadOnlyList<DocumentVersion>> ListDocumentVersionsAsync(Guid documentId, CancellationToken cancellationToken, int? limit = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<DocumentVersionRow>(new CommandDefinition(
            VersionSelect + " WHERE document_id = @DocumentId ORDER BY created_at DESC" + (limit.HasValue ? " LIMIT @Limit" : ""),
            new { DocumentId = documentId, Limit = Math.Clamp(limit ?? 1000, 1, 1000) }, cancellationToken: cancellationToken));
        return rows.Select(MapDocumentVersion).ToArray();
    }

    public async Task<IReadOnlyList<DocumentVersionHeader>> ListDocumentVersionHeadersAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken)
    {
        if (documentIds.Count == 0) return [];
        await using var connection = await OpenAsync(cancellationToken);
        var headers = new List<DocumentVersionHeader>();
        foreach (var ids in documentIds.Distinct().Chunk(200))
        {
            var rows = await connection.QueryAsync<(Guid Id, Guid DocumentId, string Revision, string Status, string CreatedBy, DateTime CreatedAt, string? Comment)>(
                new CommandDefinition("SELECT id,document_id,revision_label,version_status,created_by,created_at,comment FROM document_version WHERE document_id IN @Ids",
                    new { Ids = ids }, cancellationToken: cancellationToken));
            headers.AddRange(rows.Select(row => new DocumentVersionHeader(row.Id, row.DocumentId, RevisionLabel.Parse(row.Revision),
                Enum.Parse<DocumentVersionStatus>(row.Status), row.CreatedBy, AsUtc(row.CreatedAt), row.Comment ?? string.Empty)));
        }
        return headers;
    }

    public async Task<IReadOnlyList<BomSourceVersionProperties>> ListBomSourceVersionPropertiesAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
    {
        if (documentIds.Count == 0) return [];
        await using var connection = await OpenAsync(ct);
        var results = new List<BomSourceVersionProperties>();
        foreach (var batch in documentIds.Chunk(200))
        {
            var rows = await connection.QueryAsync<(Guid DocumentId, string RevisionLabel, string PropertySnapshotJson, DateTime CreatedAt, Guid Id, string Sha256)>(new CommandDefinition(
                "SELECT document_id,revision_label,property_snapshot_json,created_at,id,sha256 FROM document_version WHERE document_id IN @DocumentIds",
                new { DocumentIds = batch }, cancellationToken: ct));
            results.AddRange(rows.OrderByDescending(row => row.CreatedAt).Select(row => new BomSourceVersionProperties(row.DocumentId, RevisionLabel.Parse(row.RevisionLabel),
                JsonSerializer.Deserialize<Dictionary<string, string?>>(row.PropertySnapshotJson, jsonOptions) ?? [])
                { VersionId = row.Id, Sha256 = row.Sha256 }));
        }
        return results;
    }

    public async Task<IReadOnlyList<DocumentVersion>> ListProjectDocumentVersionsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<DocumentVersionRow>(new CommandDefinition(
            VersionSelect + " WHERE document_id IN (SELECT id FROM document WHERE project_id=@ProjectId)",
            new { ProjectId = projectId },
            cancellationToken: cancellationToken));
        return rows.Select(MapDocumentVersion).ToArray();
    }

    public async Task<IReadOnlyList<DocumentVersion>> ListProductionDrawingVersionsAsync(Guid projectId, IReadOnlyCollection<Guid> frozenVersionIds, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        // Production uses the package's frozen BOM; version BOM snapshots and unissued model history are unnecessary.
        // Keep drawing source versions and their reference trees for the frozen QR model and preview provenance.
        const string select = """
            SELECT id,document_id,drawing_version_number,revision_label,version_status,change_kind,storage_relative_path,
                   file_length,sha256,comment,property_snapshot_json,reference_snapshot_json,source_version_id,source_description,
                   approval_task_id,release_package_id,preview_format,preview_storage_relative_path,preview_file_length,
                   preview_sha256,preview_source_sha256,created_by,created_at
            FROM document_version
            WHERE document_id IN (SELECT id FROM document WHERE project_id=@ProjectId)
              AND (version_status='Released' OR id IN @FrozenIds OR id IN (
                  SELECT v.source_version_id FROM document_version v JOIN document d ON d.id=v.document_id
                  WHERE d.project_id=@ProjectId AND d.kind='Drawing' AND v.version_status='Released'
                    AND v.source_version_id IS NOT NULL))
            """;
        var rows = await connection.QueryAsync<DocumentVersionRow>(new CommandDefinition(
            select, new { ProjectId = projectId, FrozenIds = frozenVersionIds }, cancellationToken: cancellationToken));
        return rows.Select(MapDocumentVersion).ToArray();
    }

    public Task<IReadOnlyList<ProductionDrawingProject>> ListProductionDrawingProjectsAsync(string actor, UserRole role, CancellationToken cancellationToken)
        => ListProductionDrawingProjectsAsync(actor, role, null, cancellationToken);

    public async Task<IReadOnlyList<ProductionDrawingProject>> ListProductionDrawingProjectsAsync(string actor, UserRole role, Guid? projectId, CancellationToken cancellationToken)
    {
        if (!await HasUserPermissionAsync(actor, role, PermissionCodes.ProjectView, cancellationToken)) return [];
        IEnumerable<ProductionDrawingProjectRow> projects;
        await using (var connection = await OpenAsync(cancellationToken))
            projects = await connection.QueryAsync<ProductionDrawingProjectRow>(new CommandDefinition(
            """
            SELECT project.id,project.code,project.name,
                   unit.name AS Division,
                   COALESCE(
                     (SELECT assignment.username FROM project_assignment assignment
                      WHERE assignment.project_id=project.id AND assignment.assignment_type='PrimaryProjectManager' LIMIT 1),
                     (SELECT assignment.username FROM project_assignment assignment
                      WHERE assignment.project_id=COALESCE(project.root_project_id,project.id)
                        AND assignment.assignment_type='PrimaryProjectManager' LIMIT 1)) AS ProjectManager
            FROM project
            LEFT JOIN project root ON root.id=COALESCE(project.root_project_id,project.id)
            LEFT JOIN organization_unit unit ON unit.id=COALESCE(project.execution_unit_id,root.execution_unit_id)
            WHERE (@CompanyId IS NULL OR project.organization_id=@CompanyId)
              AND (@ProjectId IS NULL OR project.id=@ProjectId)
              AND EXISTS (
                SELECT 1 FROM document d
                JOIN document_version v ON v.document_id=d.id
                JOIN release_package p ON p.id=v.release_package_id
                WHERE d.project_id=project.id AND d.kind='Drawing' AND d.deleted_at IS NULL AND d.purged_at IS NULL
                  AND d.lifecycle_state<>'Obsolete'
                  AND v.version_status='Released' AND p.state='Published'
                  AND p.release_scope IN ('NonStandardWithDrawing','NonStandardSupplement','LegacyCombined'))
            """,
            new { CompanyId = TenantContext.CompanyId, ProjectId = projectId }, cancellationToken: cancellationToken));
        var ids = projects.Select(project => project.Id).ToArray();
        if (ids.Length == 0) return [];
        var resources = await FindProjectsAsync(ids, cancellationToken);
        var permitted = (await ApplyCapabilitiesAsync(resources, actor, cancellationToken))
            .Where(project => ProductionCenterPermissions.CanViewDrawings(project.EffectiveProjectPermissions))
            .Select(project => project.Id).ToHashSet();
        return projects.Where(project => permitted.Contains(project.Id)).Select(project => new ProductionDrawingProject(project.Id, project.Code, project.Name)
        { Division = project.Division, ProjectManager = project.ProjectManager }).ToArray();
    }

    public async Task<IReadOnlyList<ProductionDrawingItem>> ListProductionDrawingIndexAsync(string actor, UserRole role, bool includeHistory, CancellationToken cancellationToken)
    {
        var projects = (await ListProductionDrawingProjectsAsync(actor, role, cancellationToken)).ToDictionary(item => item.Id);
        if (projects.Count == 0) return [];
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<ProductionDrawingIndexRow>(new CommandDefinition(
            """
            WITH deliveries AS (
            SELECT d.project_id,d.id AS DocumentId,v.id AS VersionId,v.release_package_id,
                   p.package_number AS ReleasePackageNumber,d.drawing_number,d.name,v.revision_label,
                   v.property_snapshot_json,COALESCE(p.published_at,v.created_at) AS PublishedAt,
                   v.created_at,v.created_by AS PublishedBy,p.drawing_priority AS Priority,p.drawing_required_on AS RequiredOn
            FROM document d
            JOIN document_version v ON v.document_id=d.id
            JOIN release_package p ON p.id=v.release_package_id
            WHERE d.project_id IN @ProjectIds AND d.kind='Drawing'
              AND d.deleted_at IS NULL AND d.purged_at IS NULL AND d.lifecycle_state<>'Obsolete'
              AND v.version_status='Released' AND p.state='Published'
              AND p.release_scope IN ('NonStandardWithDrawing','NonStandardSupplement','LegacyCombined')
            UNION
            SELECT d.project_id,d.id AS DocumentId,v.id AS VersionId,p.id AS release_package_id,
                   p.package_number AS ReleasePackageNumber,d.drawing_number,d.name,v.revision_label,
                   v.property_snapshot_json,COALESCE(p.published_at,v.created_at) AS PublishedAt,
                   v.created_at,v.created_by AS PublishedBy,p.drawing_priority AS Priority,p.drawing_required_on AS RequiredOn
            FROM release_package p
            JOIN JSON_TABLE(COALESCE(p.version_bindings_json,JSON_ARRAY()), '$[*]' COLUMNS(
                document_id CHAR(36) PATH '$.documentId', version_id CHAR(36) PATH '$.versionId',
                sha256 VARCHAR(64) PATH '$.sha256', publish BOOLEAN PATH '$.publish')) binding ON binding.publish=TRUE
            JOIN document d ON d.id=UUID_TO_BIN(binding.document_id) AND d.project_id=p.project_id
            JOIN document_version v ON v.id=UUID_TO_BIN(binding.version_id) AND v.document_id=d.id AND v.sha256=binding.sha256
            WHERE p.project_id IN @ProjectIds AND d.kind='Drawing'
              AND d.deleted_at IS NULL AND d.purged_at IS NULL AND d.lifecycle_state<>'Obsolete'
              AND v.version_status='Released' AND p.state='Published'
              AND p.release_scope IN ('NonStandardWithDrawing','NonStandardSupplement','LegacyCombined')
            )
            , linked AS (
            SELECT p.id AS PackageId, UUID_TO_BIN(k.delivery_key) AS DeliveryId,
                   JSON_EXTRACT(p.pdf_title_block_snapshot_json,CONCAT('$.drawings."',k.delivery_key,'"')) AS TitleBlockJson
            FROM release_package p
            JOIN JSON_TABLE(JSON_KEYS(p.pdf_title_block_snapshot_json,'$.drawings'),'$[*]'
                COLUMNS(delivery_key CHAR(36) PATH '$')) k ON TRUE
            WHERE p.project_id IN @ProjectIds AND p.state='Published'
              AND JSON_TYPE(JSON_EXTRACT(p.pdf_title_block_snapshot_json,CONCAT('$.drawings."',k.delivery_key,'".drawingDocumentId')))='STRING'
            )
            SELECT deliveries.*, deliveries.DocumentId AS DeliveryId,
                   JSON_EXTRACT(p.pdf_title_block_snapshot_json,CONCAT('$.drawings."',BIN_TO_UUID(deliveries.DocumentId),'"')) AS TitleBlockJson
            FROM deliveries JOIN release_package p ON p.id=deliveries.release_package_id
            UNION ALL
            SELECT deliveries.*, linked.DeliveryId, linked.TitleBlockJson
            FROM deliveries JOIN linked ON linked.PackageId=deliveries.release_package_id
                AND JSON_UNQUOTE(JSON_EXTRACT(linked.TitleBlockJson,'$.drawingDocumentId'))=BIN_TO_UUID(deliveries.DocumentId)
            """, new { ProjectIds = projects.Keys.ToArray() }, cancellationToken: cancellationToken));
        var results = new List<ProductionDrawingItem>();
        foreach (var row in rows)
        {
            if (row.TitleBlockJson is not null
                && JsonSerializer.Deserialize<PdfDrawingTitleBlockSnapshot>(row.TitleBlockJson, jsonOptions) is { StrictMaterialCopy: true } drawing)
            {
                row.MaterialCopyBomItemId = drawing.SourceBomItemIds.Single();
                row.MaterialCode = drawing.Values.GetValueOrDefault("materialCode");
            }
        }
        foreach (var group in rows.GroupBy(row => (row.DocumentId, row.MaterialCopyBomItemId)))
        {
            var ordered = group.OrderByDescending(row => RevisionLabel.Parse(row.RevisionLabel).BaseRevision)
                .ThenByDescending(row => row.CreatedAt).ThenByDescending(row => row.VersionId).ThenByDescending(row => row.PublishedAt).ToArray();
            var current = ordered[0];
            foreach (var row in includeHistory ? ordered : [current])
            {
                var project = projects[row.ProjectId];
                var properties = JsonSerializer.Deserialize<Dictionary<string, string?>>(row.PropertySnapshotJson) ?? [];
                var model = properties.FirstOrDefault(item => item.Key.Split('/').Last().Equals("型号", StringComparison.OrdinalIgnoreCase)).Value;
                results.Add(new ProductionDrawingItem(project.Id, project.Code, project.Name, row.DocumentId, row.VersionId,
                    row.ReleasePackageId, row.ReleasePackageNumber, row.MaterialCode ?? row.DrawingNumber,
                    string.IsNullOrWhiteSpace(model) ? row.DrawingNumber : model.Trim(), row.Name, row.RevisionLabel,
                    AsUtc(row.PublishedAt), row.Priority, row.RequiredOn.HasValue ? DateOnly.FromDateTime(row.RequiredOn.Value) : null,
                    row.VersionId == current.VersionId && row.ReleasePackageId == current.ReleasePackageId, false, false,
                    row.VersionId == current.VersionId && row.ReleasePackageId == current.ReleasePackageId ? null : AsUtc(current.PublishedAt))
                { DeliveryId = row.DeliveryId, MaterialCopyBomItemId = row.MaterialCopyBomItemId, PublishedBy = row.PublishedBy, Division = project.Division, ProjectManager = project.ProjectManager });
            }
        }
        return results.OrderByDescending(item => item.PublishedAt).ToArray();
    }

    private sealed class ProductionDrawingIndexRow
    {
        public Guid DeliveryId { get; init; }
        public string? TitleBlockJson { get; init; }
        public Guid? MaterialCopyBomItemId { get; set; }
        public string? MaterialCode { get; set; }
        public Guid ProjectId { get; init; } public Guid DocumentId { get; init; } public Guid VersionId { get; init; } public Guid ReleasePackageId { get; init; }
        public string ReleasePackageNumber { get; init; } = ""; public string DrawingNumber { get; init; } = ""; public string Name { get; init; } = "";
        public string RevisionLabel { get; init; } = ""; public string PropertySnapshotJson { get; init; } = "{}";
        public DateTime PublishedAt { get; init; } public DateTime CreatedAt { get; init; } public string PublishedBy { get; init; } = "";
        public string Priority { get; init; } = "Normal"; public DateTime? RequiredOn { get; init; }
    }
    public async Task<DocumentVersion?> FindDocumentVersionAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await FindDocumentVersionAsync(connection, null, documentId, versionId, cancellationToken);
    }

    public async Task<DocumentCheckInResult> CheckInVersionAsync(Guid documentId, string actor, DocumentVersionCommit commit, CancellationToken cancellationToken)
    {
        var document = await FindDocumentAsync(documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        if (document.CheckoutSessionId is null) throw new PdmConflictException("当前编辑权限没有有效会话，请重新获取权限。");
        return await CheckInVersionAsync(documentId, actor, document.CheckoutSessionId.Value, commit, null, cancellationToken);
    }

    public async Task<DocumentCheckInResult> CheckInVersionAsync(Guid documentId, string actor, Guid sessionId, DocumentVersionCommit commit, CancellationToken cancellationToken)
        => await CheckInVersionAsync(documentId, actor, sessionId, commit, null, cancellationToken);

    public async Task<DocumentCheckInResult> CheckInVersionAsync(Guid documentId, string actor, Guid sessionId, DocumentVersionCommit commit, Guid? drawingReviewWritebackId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        var result = await CheckInVersionCoreAsync(connection, transaction, documentId, actor, sessionId, commit, drawingReviewWritebackId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<DocumentCheckInResult> CheckInVersionCoreAsync(MySqlConnection connection, DbTransaction transaction,
        Guid documentId, string actor, Guid sessionId, DocumentVersionCommit commit, Guid? drawingReviewWritebackId, CancellationToken cancellationToken,
        Guid? archiveBatchId = null, LockedDocumentRow? lockedByBatch = null)
    {
        // Match archive batches: serialize the project's current reference projection
        // before locking individual files. Parent CAD versions are never updated here.
        if (!archiveBatchId.HasValue)
            await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("SELECT id FROM project WHERE id=@ProjectId FOR UPDATE",
                new { commit.ReferenceSnapshot.ProjectId }, transaction, cancellationToken: cancellationToken));
        var locked = lockedByBatch ?? await LockDocumentAsync(connection, transaction, documentId, cancellationToken);
        if (locked.LifecycleState == "InReview")
            throw new PdmConflictException("图档正在发布审批，不能提交存档。");
        await ValidateArchiveUploadAsync(connection, transaction, documentId, actor, sessionId, archiveBatchId, commit.File, cancellationToken);
        if (!string.Equals(locked.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase) || locked.CheckoutSessionId != sessionId)
            throw new PdmConflictException("编辑会话已经失效，不能提交存档。请另存本地修改或重新获取权限。");
        var leaseMinutes = commit.KeepEditing ? await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT CAST(setting_value AS UNSIGNED) FROM pdm_system_setting WHERE setting_key='checkout_lease_minutes'", transaction: transaction, cancellationToken: cancellationToken)) ?? 5 : 5;
        var keepLeaseUntil = timeProvider.GetUtcNow().AddMinutes(leaseMinutes).UtcDateTime;
        var drawingReviewLocked = await IsDocumentUnderActiveDrawingReviewAsync(connection, transaction, documentId, cancellationToken);
        var controlledWriteback = drawingReviewWritebackId.HasValue
            && await IsActiveDrawingReviewWritebackAsync(connection, transaction, documentId, drawingReviewWritebackId.Value, cancellationToken);
        if (drawingReviewWritebackId.HasValue
            && !await IsActivePropertyWritebackAsync(connection, transaction, documentId, drawingReviewWritebackId.Value, cancellationToken))
            throw new PdmConflictException("审核标记回写任务已结束或已失效，未提交任何新版本。");
        if (drawingReviewLocked && !controlledWriteback)
            throw new PdmConflictException("图档正在进行图纸审核，不能提交存档。");

        var latestFile = await connection.QuerySingleOrDefaultAsync<LatestVersionFingerprintRow>(new CommandDefinition(
            """
            SELECT id, reference_snapshot_json, property_snapshot_json, sha256, JSON_UNQUOTE(JSON_EXTRACT(property_snapshot_json, '$.SourceFileSha256')) AS SourceFileSha256
            FROM document_version
            WHERE document_id=@DocumentId
            ORDER BY created_at DESC
            LIMIT 1
            """,
            new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken));
        ArchiveVersionGuard.ValidateBaseVersion(latestFile?.Id, commit.ExpectedVersionId, commit.RequireBaseVersion);
        var previousReferences = latestFile is null ? null
            : JsonSerializer.Deserialize<DocumentReferenceNode>(latestFile.ReferenceSnapshotJson, jsonOptions);
        commit.Properties.TryGetValue("SourceFileSha256", out var sourceFileSha256);
        var sameFile = latestFile is not null
            && (string.Equals(latestFile.Sha256, commit.File.Sha256, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(latestFile.SourceFileSha256)
                    && !string.IsNullOrWhiteSpace(sourceFileSha256)
                    && string.Equals(latestFile.SourceFileSha256, sourceFileSha256, StringComparison.OrdinalIgnoreCase)));
        var sameProperties = latestFile is not null && ArchiveSafety.SameProperties(
            JsonSerializer.Deserialize<Dictionary<string, string?>>(latestFile.PropertySnapshotJson, jsonOptions) ?? [], commit.Properties);
        if (commit.ReferenceSnapshot.Root.NativeIsolation != null)
        {
            if (latestFile == null || !sameProperties || previousReferences == null
                || !(ArchiveSafety.SameOwnDesignReferences(previousReferences, commit.ReferenceSnapshot.Root)
                    || ArchiveSafety.IsNativeIndexOnlyUpdate(previousReferences, commit.ReferenceSnapshot.Root)))
                throw new PdmConflictException("固化副本的来源内容或设计属性已经变化，不能作为原版本的技术副本保存。");
            NativeFileIsolation isolated;
            try { isolated = ArchiveSafety.ValidateNativeIsolation(commit.ReferenceSnapshot, latestFile.Id, latestFile.Sha256,
                commit.File.RelativePath, commit.File.Length, commit.File.Sha256); }
            catch (InvalidOperationException error) { throw new PdmRuleException(error.Message); }
            commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with
                { Root = commit.ReferenceSnapshot.Root with { NativeIsolation = isolated, UsesNativeFileInventory = true } } };
            sameFile = true;
        }
        if (!commit.IsHistoricalRestore && sameFile && sameProperties
            && (ArchiveSafety.SameOwnDesignReferences(previousReferences, commit.ReferenceSnapshot.Root)
                || previousReferences != null && ArchiveSafety.IsNativeIndexOnlyUpdate(previousReferences, commit.ReferenceSnapshot.Root)))
        {
            commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with
                { Root = commit.ReferenceSnapshot.Root with { Revision = RevisionLabel.Parse(locked.RevisionLabel), CheckedOutBy = null } } };
            var previousIndexes = await connection.QueryAsync<NativeReferenceIndexRow>(new CommandDefinition(
                """
                SELECT id,captured_at FROM reference_snapshot WHERE project_id=@ProjectId AND root_document_id=@DocumentId
                    AND JSON_EXTRACT(root_json,'$.usesNativeFileInventory')=TRUE
                    AND JSON_UNQUOTE(JSON_EXTRACT(root_json,'$.configuration'))=@Configuration
                    AND JSON_UNQUOTE(JSON_EXTRACT(root_json,'$.revision.display'))=@Revision
                """, new { commit.ReferenceSnapshot.ProjectId, DocumentId = documentId,
                    commit.ReferenceSnapshot.Root.Configuration, Revision = previousReferences?.Revision?.Display }, transaction, cancellationToken: cancellationToken));
            var previousIndexId = previousIndexes.OrderByDescending(index => index.CapturedAt).ThenByDescending(index => index.Id).FirstOrDefault()?.Id;
            var previousIndexRow = previousIndexId is null ? null : await connection.QuerySingleAsync<ReferenceSnapshotRow>(new CommandDefinition(
                "SELECT id,captured_at,root_json FROM reference_snapshot WHERE id=@Id", new { Id = previousIndexId }, transaction,
                cancellationToken: cancellationToken));
            var previousIndex = previousIndexRow == null ? null : JsonSerializer.Deserialize<DocumentReferenceNode>(previousIndexRow.RootJson, jsonOptions);
            if (commit.ReferenceSnapshot.Root.NativeIsolation == null && previousIndex?.NativeIsolation is NativeFileIsolation existing
                && existing.SourceVersionId == latestFile!.Id && existing.SourceSha256 == latestFile.Sha256
                && existing.ReferenceScopeSha256 == ArchiveSafety.NativeIsolationScope(commit.ReferenceSnapshot.Root))
                commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with
                    { Root = commit.ReferenceSnapshot.Root with { NativeIsolation = existing } } };
            commit = commit with { ReferenceSnapshot = ArchiveSafety.Rehash(commit.ReferenceSnapshot) };
            var indexChanged = commit.ReferenceSnapshot.Root.UsesNativeFileInventory
                && (previousIndex == null || !ArchiveSafety.SameReferences(previousIndex, commit.ReferenceSnapshot.Root)
                    || previousIndex.NativeIsolation != commit.ReferenceSnapshot.Root.NativeIsolation
                    || previousIndex.NativeIsolationVerified != commit.ReferenceSnapshot.Root.NativeIsolationVerified);
            if (indexChanged)
            {
                var capturedAt = timeProvider.GetUtcNow();
                if (previousIndexRow is not null && capturedAt <= AsUtc(previousIndexRow.CapturedAt))
                    capturedAt = AsUtc(previousIndexRow.CapturedAt).AddMilliseconds(1);
                commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with { CapturedAt = capturedAt } };
                await InsertReferenceSnapshotAsync(connection, transaction, commit.ReferenceSnapshot, cancellationToken);
            }
            if (commit.IsProjectRoot && (indexChanged || !await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS(SELECT 1 FROM project_reference_roots WHERE project_id=@ProjectId AND root_document_id=@DocumentId)",
                new { commit.ReferenceSnapshot.ProjectId, DocumentId = documentId }, transaction, cancellationToken: cancellationToken))))
            {
                if (!indexChanged) await InsertReferenceSnapshotAsync(connection, transaction, commit.ReferenceSnapshot, cancellationToken);
                await SetProjectReferenceRootAsync(connection, transaction, commit.ReferenceSnapshot, cancellationToken);
            }

            await ReserveHandoffAsync(connection, transaction, documentId, actor, commit, latestFile!.Id, cancellationToken);
            var unchanged = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE document SET drawing_number=COALESCE(@DrawingNumber,drawing_number),name=COALESCE(@Name,name),file_name=COALESCE(@FileName,file_name),
                    source_fingerprint_sha256=COALESCE(@SourceFileSha256,source_fingerprint_sha256),
                    checked_out_by=IF(@KeepEditing,checked_out_by,NULL),checked_out_at=IF(@KeepEditing,GREATEST(@Now,TIMESTAMPADD(MICROSECOND,1,checked_out_at)),NULL),
                    checkout_session_id=IF(@KeepEditing,checkout_session_id,NULL),checkout_machine=IF(@KeepEditing,checkout_machine,NULL),
                    checkout_last_heartbeat_at=IF(@KeepEditing,@Now,NULL),checkout_lease_expires_at=IF(@KeepEditing,@KeepLeaseUntil,NULL),
                    checkout_release_requested_by=IF(@KeepEditing,checkout_release_requested_by,NULL),
                    checkout_release_requested_at=IF(@KeepEditing,checkout_release_requested_at,NULL),
                    checkout_release_request_reason=IF(@KeepEditing,checkout_release_request_reason,NULL),updated_at=@Now,row_version=row_version+1
                WHERE id=@DocumentId AND row_version=@RowVersion AND checked_out_by=@Actor AND checkout_session_id=@SessionId
                """,
                new { DocumentId = documentId, Actor = actor, SessionId = sessionId, RowVersion = locked.RowVersion, Now = timeProvider.GetUtcNow().UtcDateTime, commit.DrawingNumber, commit.Name, commit.FileName, SourceFileSha256 = sourceFileSha256, commit.KeepEditing, KeepLeaseUntil = keepLeaseUntil }, transaction, cancellationToken: cancellationToken));
            if (unchanged != 1) throw new PdmConflictException("图档编辑状态已经变化，请刷新后重试。");
            var unchangedDocument = await FindDocumentAsync(connection, transaction, documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
            if (!archiveBatchId.HasValue)
                await RefreshWorkingReferenceRootsAsync(connection, transaction, unchangedDocument.ProjectId, actor, timeProvider.GetUtcNow(), cancellationToken);
            return new DocumentCheckInResult(unchangedDocument, null, false) { HandoffTo = commit.HandoffTo };
        }

        var nextRevision = await NextWorkRevisionAsync(connection, transaction, locked, cancellationToken);
        commit = commit with { ReferenceSnapshot = commit.ReferenceSnapshot with
            { Root = commit.ReferenceSnapshot.Root with { Revision = nextRevision, CheckedOutBy = null } } };
        // 受控属性回写只写入属性、不修改几何；下游据此把版本变化与真实内容修改区分开。
        var changeKind = controlledWriteback ? DocumentVersionChangeKind.PropertyWriteback : commit.ChangeKind;
        var drawingNumber = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COALESCE(MAX(drawing_version_number),0)+1 FROM document_version WHERE document_id=@DocumentId",
            new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken));
        var version = CreateVersion(documentId, nextRevision, actor, commit with { ChangeKind = changeKind }, timeProvider.GetUtcNow(), DocumentVersionStatus.Work)
            with { DrawingVersionNumber = drawingNumber };
        // A batch may contain context links to versions determined later in this
        // transaction. Insert its immutable versions only after all links are bound.
        if (!archiveBatchId.HasValue)
            await InsertVersionAsync(connection, transaction, version, cancellationToken);
        await InsertReferenceSnapshotAsync(connection, transaction, commit.ReferenceSnapshot, cancellationToken);
        if (commit.IsProjectRoot)
        {
            await SetProjectReferenceRootAsync(connection, transaction, commit.ReferenceSnapshot, cancellationToken);
        }

        await ReserveHandoffAsync(connection, transaction, documentId, actor, commit, version.Id, cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE document SET drawing_number=COALESCE(@DrawingNumber,drawing_number),name=COALESCE(@Name,name),file_name=COALESCE(@FileName,file_name),
                source_fingerprint_sha256=COALESCE(@SourceFileSha256,source_fingerprint_sha256),
                revision_label=@Revision,lifecycle_state='Work',checked_out_by=IF(@KeepEditing,checked_out_by,NULL),checked_out_at=IF(@KeepEditing,GREATEST(@Now,TIMESTAMPADD(MICROSECOND,1,checked_out_at)),NULL),
                checkout_session_id=IF(@KeepEditing,checkout_session_id,NULL),checkout_machine=IF(@KeepEditing,checkout_machine,NULL),
                checkout_last_heartbeat_at=IF(@KeepEditing,@Now,NULL),checkout_lease_expires_at=IF(@KeepEditing,@KeepLeaseUntil,NULL),
                checkout_release_requested_by=IF(@KeepEditing,checkout_release_requested_by,NULL),checkout_release_requested_at=IF(@KeepEditing,checkout_release_requested_at,NULL),
                checkout_release_request_reason=IF(@KeepEditing,checkout_release_request_reason,NULL),
                updated_at=@Now,row_version=row_version+1
            WHERE id=@DocumentId AND row_version=@RowVersion AND checked_out_by=@Actor AND checkout_session_id=@SessionId
            """,
            new { DocumentId = documentId, Revision = nextRevision.Display, Actor = actor, SessionId = sessionId, RowVersion = locked.RowVersion, Now = version.CreatedAt.UtcDateTime, commit.DrawingNumber, commit.Name, commit.FileName, SourceFileSha256 = sourceFileSha256, commit.KeepEditing, KeepLeaseUntil = keepLeaseUntil }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("图档已被其他存档操作更新，本次存档未生效。");
        var document = await FindDocumentAsync(connection, transaction, documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        if (!archiveBatchId.HasValue)
        {
            if (document.Kind == DocumentKind.Drawing)
                document = await AdoptArchivedReviewDrawingAsync(connection, transaction, document, version, cancellationToken);
            await RefreshWorkingReferenceRootsAsync(connection, transaction, document.ProjectId, actor, version.CreatedAt, cancellationToken);
        }
        return new DocumentCheckInResult(document, version, true) { HandoffTo = commit.HandoffTo };
    }

    public async Task<DocumentVersion> PublishDocumentVersionAsync(Guid documentId, Guid sourceVersionId, Guid releasePackageId, Guid approvalTaskId, string actor, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var locked = await LockDocumentAsync(connection, transaction, documentId, cancellationToken);
        var source = await FindDocumentVersionAsync(connection, transaction, documentId, sourceVersionId, cancellationToken) ?? throw new PdmNotFoundException("待发布工作版本不存在。");
        if (source.Status != DocumentVersionStatus.Work) throw new PdmConflictException("只能从工作版本生成正式版本。");
        if (!string.Equals(source.Revision.Display, locked.RevisionLabel, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("只能发布图档当前最新的工作版本。");
        var packageState = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT state FROM release_package WHERE id=@ReleasePackageId FOR UPDATE", new { ReleasePackageId = releasePackageId }, transaction, cancellationToken: cancellationToken));
        if (packageState is null) throw new PdmNotFoundException("发布包不存在。");
        if (packageState is not ("Publishing" or "Published")) throw new PdmConflictException("发布包尚未审批通过，不能生成正式版本。");
        var taskMatches = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM approval_task WHERE id=@ApprovalTaskId AND release_package_id=@ReleasePackageId AND decision_value='Approved'", new { ApprovalTaskId = approvalTaskId, ReleasePackageId = releasePackageId }, transaction, cancellationToken: cancellationToken));
        if (taskMatches != 1) throw new PdmConflictException("最终批准记录与发布包不匹配或尚未批准。");
        var releasedRevision = source.Revision.Release();
        var released = source with
        {
            Id = Guid.NewGuid(), Revision = releasedRevision, Status = DocumentVersionStatus.Released,
            CreatedBy = actor, CreatedAt = timeProvider.GetUtcNow(), ChangeNote = $"审批发布{releasedRevision.Display}",
            SourceVersionId = source.Id, SourceDescription = $"由{source.Revision.Display}审批发布",
            ApprovalTaskId = approvalTaskId, ReleasePackageId = releasePackageId
        };
        await InsertVersionAsync(connection, transaction, released, cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE document SET revision_label=@Revision,lifecycle_state='Released',checked_out_by=NULL,checked_out_at=NULL,checkout_session_id=NULL,checkout_machine=NULL,checkout_last_heartbeat_at=NULL,checkout_lease_expires_at=NULL,checkout_release_requested_by=NULL,checkout_release_requested_at=NULL,checkout_release_request_reason=NULL,updated_at=@Now,row_version=row_version+1 WHERE id=@DocumentId AND row_version=@RowVersion",
            new { DocumentId = documentId, Revision = releasedRevision.Display, RowVersion = locked.RowVersion, Now = released.CreatedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("图档版本已变化，不能重复发布。");
        await transaction.CommitAsync(cancellationToken);
        return released;
    }

    public async Task<IReadOnlyList<ReleasePreviewSource>> ListReleasePreviewSourcesAsync(Guid releasePackageId, CancellationToken cancellationToken)
    {
        var bound = await FindReleasePackageAsync(releasePackageId, cancellationToken);
        if (bound is not null && !ReleasePreviewPolicy.RequiresConversion(bound)) return [];
        if (bound?.VersionBindings is not null) return await ReleaseBoundSourceReader.ReadAsync(this, bound, true, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var package = await connection.QuerySingleOrDefaultAsync<PackagePublishRow>(new CommandDefinition(
            "SELECT project_id,reference_snapshot_id,state,non_standard_bom_snapshot_json FROM release_package WHERE id=@PackageId",
            new { PackageId = releasePackageId }, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("发布包不存在。");
        // 转图与发布解耦：首次发布时包处于"发布中"，后台重试转图时包已经是"已发布"。
        if (package.State is not (nameof(ReleasePackageState.Publishing) or nameof(ReleasePackageState.Published)))
            throw new PdmConflictException("发布包尚未进入服务器转换状态。");
        if (!package.ReferenceSnapshotId.HasValue)
            return [];
        var rootJson = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT root_json FROM reference_snapshot WHERE id=@SnapshotId AND project_id=@ProjectId",
            new { SnapshotId = package.ReferenceSnapshotId.Value, package.ProjectId }, cancellationToken: cancellationToken))
            ?? throw new PdmConflictException("发布包引用树快照不存在。");
        var root = JsonSerializer.Deserialize<DocumentReferenceNode>(rootJson, jsonOptions)
            ?? throw new InvalidDataException("发布包引用树快照损坏。");
        // 转图范围：只转非标件BOM中的物料（零件出STEP、其关联2D工程图出PDF），装配体不作为转换目标，
        // 标准件/外购件等其他零件不转图。
        var nonStandardModels = ParseNonStandardModels(package.NonStandardBomSnapshotJson);
        IReadOnlyList<Guid> previewScope = nonStandardModels.Count == 0
            ? []
            : await ResolvePreviewScopeAsync(connection, root, nonStandardModels, null, cancellationToken);
        var rootDocumentIds = EnumerateDocumentIds(root).Distinct().ToArray();
        if (rootDocumentIds.Length > 0)
        {
            var rootDrawings = await connection.QueryAsync<Guid>(new CommandDefinition(
                "SELECT id FROM document WHERE id IN @Ids AND kind='Drawing'",
                new { Ids = rootDocumentIds }, cancellationToken: cancellationToken));
            previewScope = previewScope.Concat(rootDrawings).Distinct().ToArray();
        }
        var sources = new List<ReleasePreviewSource>();
        foreach (var documentId in previewScope)
        {
            var versionFilter = package.State == nameof(ReleasePackageState.Published)
                ? " AND v.release_package_id=@PackageId AND v.version_status='Released' "
                : " AND v.version_status='Work' ";
            var row = await connection.QuerySingleOrDefaultAsync<ReleasePreviewSourceRow>(new CommandDefinition(
                """
                SELECT d.id document_id,d.drawing_number,d.file_name,d.kind,
                       v.id source_version_id,v.revision_label,v.storage_relative_path,v.file_length,v.sha256,v.property_snapshot_json
                FROM document d
                INNER JOIN document_version v ON v.document_id=d.id
                WHERE d.id=@DocumentId AND d.kind IN ('Part','Drawing')
                """ + versionFilter + """
                ORDER BY v.created_at DESC
                LIMIT 1
                """,
                new { DocumentId = documentId, PackageId = releasePackageId }, cancellationToken: cancellationToken));
            if (row is null) continue;
            var properties = JsonSerializer.Deserialize<Dictionary<string, string?>>(row.PropertySnapshotJson, jsonOptions) ?? [];
            properties.TryGetValue("SourceFileSha256", out var sourceSha256);
            sources.Add(new ReleasePreviewSource(
                row.DocumentId,
                row.SourceVersionId,
                row.DrawingNumber,
                row.FileName,
                Enum.Parse<DocumentKind>(row.Kind),
                row.StorageRelativePath,
                row.FileLength,
                row.Sha256,
                package.State == nameof(ReleasePackageState.Published) || string.IsNullOrWhiteSpace(sourceSha256)
                    ? row.Sha256 : sourceSha256,
                package.State == nameof(ReleasePackageState.Published)
                    ? row.RevisionLabel : RevisionLabel.Parse(row.RevisionLabel).Release().Display));
        }
        return sources;
    }

    /// <summary>
    /// 发布包引用树上的全部图档（含不参与转图的标准件/外购件）：转图时作为参考文件一起送到转图电脑，
    /// SolidWorks 打开装配体时才能解析被引用的其它零件。
    /// </summary>
    public async Task<IReadOnlyList<ReleasePreviewSource>> ListReleaseReferenceSourcesAsync(Guid releasePackageId, CancellationToken cancellationToken)
    {
        var bound = await FindReleasePackageAsync(releasePackageId, cancellationToken);
        if (bound?.VersionBindings is not null) return await ReleaseBoundSourceReader.ReadAsync(this, bound, false, cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var package = await connection.QuerySingleOrDefaultAsync<PackagePublishRow>(new CommandDefinition(
            "SELECT project_id,reference_snapshot_id,state,non_standard_bom_snapshot_json FROM release_package WHERE id=@PackageId",
            new { PackageId = releasePackageId }, cancellationToken: cancellationToken));
        if (package is null || !package.ReferenceSnapshotId.HasValue) return [];
        var rootJson = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT root_json FROM reference_snapshot WHERE id=@SnapshotId AND project_id=@ProjectId",
            new { SnapshotId = package.ReferenceSnapshotId.Value, package.ProjectId }, cancellationToken: cancellationToken));
        if (string.IsNullOrWhiteSpace(rootJson)) return [];
        var root = JsonSerializer.Deserialize<DocumentReferenceNode>(rootJson, jsonOptions);
        if (root is null) return [];
        var documentIds = EnumerateDocumentIds(root).Distinct().ToArray();
        if (documentIds.Length == 0) return [];
        var sources = new List<ReleasePreviewSource>();
        // 逐个图档取最新版本：与转图源清单同样的写法，避免一次性大排序把 MySQL 排序内存打爆。
        foreach (var documentId in documentIds)
        {
            var versionFilter = package.State == nameof(ReleasePackageState.Published)
                ? " AND (v.release_package_id=@PackageId OR v.created_at <= (SELECT created_at FROM release_package WHERE id=@PackageId)) "
                : " AND v.version_status='Work' ";
            var row = await connection.QuerySingleOrDefaultAsync<ReleasePreviewSourceRow>(new CommandDefinition(
                """
                SELECT d.id document_id,d.drawing_number,d.file_name,d.kind,
                       v.id source_version_id,v.storage_relative_path,v.file_length,v.sha256,v.property_snapshot_json
                FROM document d
                INNER JOIN document_version v ON v.document_id=d.id
                WHERE d.id=@DocumentId AND d.kind IN ('Part','Drawing')
                """ + versionFilter + """
                ORDER BY (v.release_package_id=@PackageId) DESC,v.created_at DESC
                LIMIT 1
                """,
                new { DocumentId = documentId, PackageId = releasePackageId }, cancellationToken: cancellationToken));
            if (row is null) continue;
            var properties = JsonSerializer.Deserialize<Dictionary<string, string?>>(row.PropertySnapshotJson, jsonOptions) ?? [];
            properties.TryGetValue("SourceFileSha256", out var sourceSha256);
            sources.Add(new ReleasePreviewSource(
                row.DocumentId,
                row.SourceVersionId,
                row.DrawingNumber,
                row.FileName,
                Enum.Parse<DocumentKind>(row.Kind),
                row.StorageRelativePath,
                row.FileLength,
                row.Sha256,
                string.IsNullOrWhiteSpace(sourceSha256) ? row.Sha256 : sourceSha256));
        }
        return sources;
    }

    /// <summary>
    /// 解析转图范围：非标件BOM物料在引用树上的节点 + 这些节点的上级装配体 + 物料关联的2D工程图（转PDF）。
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> ResolvePreviewScopeAsync(
        MySqlConnection connection,
        DocumentReferenceNode root,
        HashSet<Guid> nonStandardModels,
        DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var scope = new HashSet<Guid>();

        bool Visit(DocumentReferenceNode node)
        {
            if (node.Role == ReferenceRole.ExternalFileDependency) return false;
            var isTarget = node.DocumentId is Guid own && nonStandardModels.Contains(own);
            foreach (var child in node.Children) isTarget |= Visit(child);
            if (isTarget && node.DocumentId is Guid id) scope.Add(id);
            return isTarget;
        }

        Visit(root);
        if (scope.Count == 0) return [];
        foreach (var drawing in await ResolveNonStandardDrawingIdsAsync(connection, scope, transaction, cancellationToken)) scope.Add(drawing);
        return [.. scope];
    }

    /// <summary>非标件BOM中物料对应的2D工程图（模型→图纸关系）：转图出PDF，发布时随物料一起转正式版本。</summary>
    private static async Task<IReadOnlyList<Guid>> ResolveNonStandardDrawingIdsAsync(
        MySqlConnection connection,
        IEnumerable<Guid> candidateModels,
        DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var modelIds = candidateModels.Distinct().ToArray();
        if (modelIds.Length == 0) return [];
        return (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT drawing_document_id FROM document_model_drawing_relation WHERE model_document_id IN @ModelIds",
            new { ModelIds = modelIds }, transaction, cancellationToken: cancellationToken))).ToArray();
    }

    /// <summary>非标件BOM快照里的来源模型（转图与发布的图纸范围都以它为准）。</summary>
    private HashSet<Guid> ParseNonStandardModels(string snapshotJson) =>
        (JsonSerializer.Deserialize<List<BomItem>>(snapshotJson, jsonOptions) ?? [])
            .Where(item => item.SourceDocumentId.HasValue)
            .Select(item => item.SourceDocumentId!.Value)
            .ToHashSet();

    public Task<IReadOnlyList<DocumentVersion>> PublishReleasePackageVersionsAsync(
        Guid releasePackageId,
        Guid approvalTaskId,
        string actor,
        IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews,
        IReadOnlyDictionary<Guid, FormalDrawingSource> formalDrawings,
        CancellationToken cancellationToken) => RetryPublishTransactionAsync(
            () => PublishReleasePackageVersionsOnceAsync(releasePackageId, approvalTaskId, actor, previews, formalDrawings, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DocumentVersion>> PublishReleasePackageVersionsOnceAsync(
        Guid releasePackageId,
        Guid approvalTaskId,
        string actor,
        IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews,
        IReadOnlyDictionary<Guid, FormalDrawingSource> formalDrawings,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        var package = await connection.QuerySingleOrDefaultAsync<PackagePublishRow>(new CommandDefinition(
            "SELECT project_id,reference_snapshot_id,state,non_standard_bom_snapshot_json,version_bindings_json FROM release_package WHERE id=@PackageId FOR UPDATE",
            new { PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmNotFoundException("发布包不存在。");
        if (package.State != ReleasePackageState.Publishing.ToString()) throw new PdmConflictException("发布包尚未进入发布状态。");
        var taskMatches = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM approval_task WHERE id=@ApprovalTaskId AND release_package_id=@PackageId AND decision_value='Approved'",
            new { ApprovalTaskId = approvalTaskId, PackageId = releasePackageId }, transaction, cancellationToken: cancellationToken));
        if (taskMatches != 1) throw new PdmConflictException("最终批准记录与发布包不匹配或尚未批准。");
        if (!package.ReferenceSnapshotId.HasValue)
        {
            await transaction.CommitAsync(cancellationToken);
            return [];
        }
        var rootJson = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT root_json FROM reference_snapshot WHERE id=@SnapshotId AND project_id=@ProjectId",
            new { SnapshotId = package.ReferenceSnapshotId.Value, package.ProjectId }, transaction, cancellationToken: cancellationToken))
            ?? throw new PdmConflictException("发布包引用树快照不存在。");
        var root = JsonSerializer.Deserialize<DocumentReferenceNode>(rootJson, jsonOptions)
            ?? throw new InvalidDataException("发布包引用树快照损坏。");

        var documentIds = EnumerateDocumentIds(root).Distinct().ToList();
        // 非标件BOM中物料关联的2D工程图随发布一起转正式版本：转图时生成PDF，交付包与"机械发布"目录才有图纸。
        var nonStandardModels = ParseNonStandardModels(package.NonStandardBomSnapshotJson);
        documentIds.AddRange(await ResolveNonStandardDrawingIdsAsync(connection,
            EnumerateDocumentIds(root).Distinct().Where(nonStandardModels.Contains), transaction, cancellationToken));
        var bindings = package.VersionBindingsJson is null ? null : JsonSerializer.Deserialize<ReleaseVersionBinding[]>(package.VersionBindingsJson, jsonOptions);
        var distinctDocumentIds = bindings is null ? documentIds.Distinct().ToArray() : bindings.Where(item => item.Publish && item.RequiresPromotion).Select(item => item.DocumentId).ToArray();
        if (distinctDocumentIds.Length == 0) { await transaction.CommitAsync(cancellationToken); return []; }
        documentIds = distinctDocumentIds.ToList();
        // Match drawing-review lock order, regardless of assembly-tree traversal order.
        var lockedDocuments = (await connection.QueryAsync<LockedDocumentRow>(new CommandDefinition(
            "SELECT id,kind,revision_label,checked_out_by,checkout_session_id,row_version FROM document WHERE id IN @DocumentIds ORDER BY id FOR UPDATE",
            new { DocumentIds = distinctDocumentIds }, transaction, cancellationToken: cancellationToken))).ToDictionary(item => item.Id);
        if (lockedDocuments.Count != distinctDocumentIds.Length) throw new PdmNotFoundException("图档不存在。");
        var releasedVersions = new List<DocumentVersion>();
        foreach (var documentId in distinctDocumentIds)
        {
            var locked = lockedDocuments[documentId];
            var sourceRow = await connection.QuerySingleOrDefaultAsync<DocumentVersionRow>(new CommandDefinition(
                VersionSelect + " WHERE document_id=@DocumentId ORDER BY created_at DESC LIMIT 1",
                new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken));
            if (sourceRow is null) continue;
            var source = MapDocumentVersion(sourceRow);
            var binding = bindings?.Single(item => item.Publish && item.DocumentId == documentId);
            if (binding is not null && (source.Id != binding.VersionId || source.Sha256 != binding.Sha256)
                && !(source.Status == DocumentVersionStatus.Released && source.ReleasePackageId == releasePackageId && source.SourceVersionId == binding.VersionId))
                throw new PdmConflictException("发布绑定的源版本已变化，已停止整批发布，未自动切换图纸版本。");
            if (source.Status == DocumentVersionStatus.Released) continue;
            if (!string.Equals(source.Revision.Display, locked.RevisionLabel, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException($"图档{documentId}最新工作版本已变化，发布包不能继续发布。");
            DocumentPreviewArtifact? preview = null;
            // 转图与发布解耦：发布时缺预览不再阻断正式版本生成，预览由后台转图任务补齐。
            if (Enum.Parse<DocumentKind>(locked.Kind) is DocumentKind.Assembly or DocumentKind.Part or DocumentKind.Drawing)
                previews.TryGetValue(documentId, out preview);
            var revision = source.Revision.Release();
            FormalDrawingSource? formal = null;
            if (Enum.Parse<DocumentKind>(locked.Kind) == DocumentKind.Drawing)
            {
                if (!formalDrawings.TryGetValue(documentId, out formal)
                    || formal.SourceVersionId != source.Id
                    || !string.Equals(formal.Revision, revision.Display, StringComparison.OrdinalIgnoreCase)
                    || formal.FileLength <= 0 || string.IsNullOrWhiteSpace(formal.Sha256))
                    throw new PdmConflictException($"工程图{documentId}的正式源图与审批版本不匹配，发布已停止。");
                if (preview is not null && !string.Equals(preview.SourceSha256, formal.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PdmConflictException($"工程图{documentId}的PDF不是从正式源图转换的，发布已停止。");
            }
            var released = source with
            {
                Id = Guid.NewGuid(), Revision = revision, Status = DocumentVersionStatus.Released,
                StorageRelativePath = formal?.StorageRelativePath ?? source.StorageRelativePath,
                FileLength = formal?.FileLength ?? source.FileLength,
                Sha256 = formal?.Sha256 ?? source.Sha256,
                CreatedBy = actor, CreatedAt = timeProvider.GetUtcNow(), ChangeNote = $"审批发布{revision.Display}",
                SourceVersionId = source.Id, SourceDescription = $"由{source.Revision.Display}审批发布",
                ApprovalTaskId = approvalTaskId, ReleasePackageId = releasePackageId, Preview = preview
            };
            await InsertVersionAsync(connection, transaction, released, cancellationToken);
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE document SET revision_label=@Revision,lifecycle_state='Released',checked_out_by=NULL,checked_out_at=NULL,checkout_session_id=NULL,checkout_machine=NULL,checkout_last_heartbeat_at=NULL,checkout_lease_expires_at=NULL,checkout_release_requested_by=NULL,checkout_release_requested_at=NULL,checkout_release_request_reason=NULL,updated_at=@Now,row_version=row_version+1 WHERE id=@DocumentId AND row_version=@RowVersion",
                new { DocumentId = documentId, Revision = revision.Display, RowVersion = locked.RowVersion, Now = released.CreatedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
            if (affected != 1) throw new PdmConflictException("图档版本已变化，发布包正式版本事务未生效。");
            releasedVersions.Add(released);
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE document SET lifecycle_state='Released',updated_at=@Now,row_version=row_version+1 WHERE id IN @DocumentIds AND lifecycle_state='InReview'",
            new { DocumentIds = documentIds, Now = timeProvider.GetUtcNow().UtcDateTime }, transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return releasedVersions;
    }

    private static IEnumerable<Guid> EnumerateDocumentIds(DocumentReferenceNode node)
    {
        if (node.DocumentId.HasValue) yield return node.DocumentId.Value;
        foreach (var child in node.Children)
            foreach (var id in EnumerateDocumentIds(child)) yield return id;
    }

    /// <summary>记录发布包的转图状态：转图是发布之后的独立事项，失败不影响发布结果。</summary>
    public async Task<ReleasePackage> MarkReleasePreviewStateAsync(Guid releasePackageId, string state, string? error, int attempts, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE release_package SET preview_state=@State,preview_error=@Error,preview_attempts=@Attempts,preview_updated_at=@UpdatedAt,row_version=row_version+1 WHERE id=@PackageId",
            new { PackageId = releasePackageId, State = state, Error = error, Attempts = attempts, UpdatedAt = updatedAt.UtcDateTime },
            cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmNotFoundException("发布包不存在。");
        return await FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
    }

    /// <summary>列出需要继续转图的已发布包（待处理，或失败但未超过重试上限）。</summary>
    private const string PreviewRetryDueSql = """
        preview_attempts=0 OR preview_updated_at IS NULL
        OR TIMESTAMPDIFF(SECOND, preview_updated_at, UTC_TIMESTAMP(6)) >=
           CASE preview_attempts WHEN 1 THEN 15 WHEN 2 THEN 60 ELSE 180 END
        """;

    public async Task<IReadOnlyList<ReleasePackage>> ListReleasePackagesAwaitingPreviewAsync(int maxAttempts, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var ids = await connection.QueryAsync<Guid>(new CommandDefinition(
            $"""
            SELECT id FROM release_package
            WHERE state='Published'
              AND (release_scope IN ('NonStandardLongLead','NonStandardWithDrawing','NonStandardSupplement')
                OR (release_scope='LegacyCombined' AND locks_documents=1))
              AND (preview_state IN ('Pending','WaitingForServer','Failed')
                OR (release_scope='NonStandardLongLead' AND COALESCE(preview_state,'None')='None'
                  AND JSON_LENGTH(version_bindings_json)>0 AND JSON_LENGTH(drawing_review_json,'$.items')>0))
              AND NOT (preview_state='Failed' AND COALESCE(preview_error,'') LIKE '逐项转图结果：%')
              AND preview_attempts < @MaxAttempts
              AND (preview_state='WaitingForServer' OR {PreviewRetryDueSql})
            ORDER BY preview_updated_at IS NULL DESC, preview_updated_at, created_at
            LIMIT @Limit
            """,
            new { MaxAttempts = maxAttempts, Limit = limit }, cancellationToken: cancellationToken));
        var packages = new List<ReleasePackage>();
        foreach (var id in ids)
        {
            var package = await FindReleasePackageAsync(id, cancellationToken);
            if (package is not null) packages.Add(package);
        }
        return packages;
    }

    /// <summary>服务重启/崩溃后恢复：把停留在"发布中"的发布包标记为发布失败，避免整单卡死、BOM 一直锁定。</summary>
    public async Task<int> RecoverInterruptedPublishesAsync(string reason, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE release_package SET state='PublishFailed',publish_error=@Reason,row_version=row_version+1 WHERE state='Publishing'",
            new { Reason = reason }, cancellationToken: cancellationToken));
    }

    /// <summary>服务重启/崩溃后恢复：把停留在"转换中"的转图任务重新排队（转图本身可重入）。</summary>
    public async Task<int> RecoverInterruptedPreviewRunsAsync(string reason, DateTimeOffset startedBefore, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        // 与 preview_updated_at 的 DATETIME(6) 对齐，边界上的任务保留。旧版本未记录启动时间时按中断处理。
        var before = startedBefore.UtcDateTime.AddTicks(-(startedBefore.UtcTicks % TimeSpan.TicksPerMicrosecond));
        return await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE release_package
            SET preview_state=IF(state='PublishFailed','Failed','Pending'),
                preview_error=IF(state='PublishFailed','本次发布已失败，后台转图已停止。请查看实际失败环节。',@Reason),
                preview_updated_at=@UpdatedAt,row_version=row_version+1
            WHERE state IN ('Published','PublishFailed') AND preview_state='Running'
                AND (preview_updated_at IS NULL OR preview_updated_at<@BeforeUtc)
            """,
            new { Reason = reason, UpdatedAt = timeProvider.GetUtcNow().UtcDateTime, BeforeUtc = before }, cancellationToken: cancellationToken));
    }

    /// <summary>列出最近发布的发布包（服务重启后用于补登记发布成品归档）。</summary>
    public async Task<IReadOnlyList<Guid>> ListRecentPublishedReleasePackageIdsAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return (await connection.QueryAsync<Guid>(new CommandDefinition(
            $"""
            SELECT id FROM release_package
            WHERE state='Published' AND published_path IS NOT NULL
            ORDER BY COALESCE(published_at, created_at) DESC
            LIMIT @Limit
            """,
            new { Limit = limit }, cancellationToken: cancellationToken))).ToArray();
    }

    /// <summary>把转图结果补挂到发布包对应的正式版本（发布时缺预览的正式版本后补 STEP/PDF）。</summary>
    /// <summary>列出停留在“发布中”的发布包（服务重启后用于自动续跑发布）。</summary>
    public async Task<IReadOnlyList<Guid>> ListPublishingReleasePackageIdsAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return (await connection.QueryAsync<Guid>(new CommandDefinition(
            $"""
            SELECT release_package.id FROM release_package
              JOIN project ON project.id=release_package.project_id
            WHERE state='Publishing'
              AND NOT EXISTS (
                  SELECT 1 FROM project_work_control control
                  WHERE control.project_id IN (project.id, COALESCE(project.root_project_id, project.parent_project_id, project.id))
                    AND control.stage IN @StoppedStages)
              AND NOT EXISTS (
                  SELECT 1 FROM project_plan plan
                  WHERE plan.project_id IN (project.id, COALESCE(project.root_project_id, project.parent_project_id, project.id))
                    AND plan.current_stage IN @StoppedStages
                    AND NOT EXISTS (SELECT 1 FROM project_work_control control WHERE control.project_id = plan.project_id)
                    AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(plan.payload_json, '$.isDeleted')), 'false')='false')
              AND (preview_state<>'Failed' OR (release_scope NOT IN ('NonStandardLongLead','NonStandardWithDrawing','NonStandardSupplement') AND (release_scope<>'LegacyCombined' OR locks_documents=0)))
              AND (preview_state<>'Pending' OR {PreviewRetryDueSql})
            ORDER BY preview_updated_at IS NULL DESC, preview_updated_at, release_package.created_at LIMIT @Limit
            """,
            new { Limit = limit, StoppedStages = new[] { ProjectPlanStage.Paused, ProjectPlanStage.Cancelled, ProjectPlanStage.Terminated } }, cancellationToken: cancellationToken))).ToArray();
    }

    /// <summary>把转图结果补挂到发布包对应的正式版本（发布时缺预览的正式版本后补 STEP/PDF）。</summary>
    public async Task<IReadOnlyList<DocumentVersion>> AttachReleasePreviewArtifactsAsync(Guid releasePackageId, IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews, CancellationToken cancellationToken)
    {
        if (previews.Count == 0) return [];
        var package = await FindReleasePackageAsync(releasePackageId, cancellationToken) ?? throw new PdmNotFoundException("发布包不存在。");
        var reusedIds = package.VersionBindings?.Where(item => item.Publish && !item.RequiresPromotion).Select(item => item.VersionId).ToArray() ?? [];
        // Dapper expands an empty IN list into a subquery; keeping it in OR makes MySQL
        // scan every version (including large snapshots) instead of the package index.
        var versionScope = reusedIds.Length == 0 ? "release_package_id=@PackageId" : "(release_package_id=@PackageId OR id IN @ReusedIds)";
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<DocumentVersionRow>(new CommandDefinition(
            // 不按 created_at 排序：document_version 行含多个大 JSON 快照，排序会超出 MySQL 排序内存（Out of sort memory），
            // 而这里的调用方按图档匹配预览，顺序无关。
            VersionSelect + " WHERE version_status='Released' AND " + versionScope,
            new { PackageId = releasePackageId, ReusedIds = reusedIds }, cancellationToken: cancellationToken));
        var updated = new List<DocumentVersion>();
        var modelArtifacts = new Dictionary<Guid, DocumentPreviewArtifact>(package.ModelDeliveryArtifacts);
        var pdfArtifacts = new Dictionary<Guid, DocumentPreviewArtifact>(package.PdfDeliveryArtifacts);
        MaterialCopyDelivery.AttachVariants(package, previews, pdfArtifacts);
        foreach (var binding in package.VersionBindings?.Where(item => !item.Publish) ?? [])
        {
            if (!previews.TryGetValue(binding.DocumentId, out var artifact)) continue;
            var document = await FindDocumentAsync(binding.DocumentId, cancellationToken);
            var source = await FindDocumentVersionAsync(binding.DocumentId, binding.VersionId, cancellationToken);
            var format = ReleasePreviewService.FrozenDeliveryFormat(package, binding, document?.Kind);
            if (source is null || source.Sha256 != binding.Sha256 || artifact.Format != format
                || !string.Equals(artifact.SourceSha256, binding.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException("交付件格式或来源与发布包冻结版本不一致，未挂接。");
            (format == DocumentPreviewFormat.Pdf ? pdfArtifacts : modelArtifacts)[binding.DocumentId] = artifact;
            updated.Add(source with { Preview = artifact });
        }
        if (updated.Count > 0)
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE release_package SET model_delivery_artifacts_json=@Models,pdf_delivery_artifacts_json=@Drawings WHERE id=@Id",
                new { Id = package.Id, Models = JsonSerializer.Serialize(modelArtifacts, jsonOptions),
                    Drawings = JsonSerializer.Serialize(pdfArtifacts, jsonOptions) }, cancellationToken: cancellationToken));
        foreach (var row in rows)
        {
            var version = MapDocumentVersion(row);
            if (!previews.TryGetValue(version.DocumentId, out var preview)) continue;
            if (reusedIds.Contains(version.Id) && !string.Equals(preview.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException("复用图纸的转图来源与固定正式版本不一致。");
            if (preview.Format == DocumentPreviewFormat.Pdf && version.SourceVersionId.HasValue)
            {
                var originalPath = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT storage_relative_path FROM document_version WHERE id=@SourceId",
                    new { SourceId = version.SourceVersionId.Value }, cancellationToken: cancellationToken));
                if (!string.Equals(originalPath, version.StorageRelativePath, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(preview.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PdmConflictException($"工程图{version.DocumentId}的PDF来源不是该正式源图。");
            }
            if (reusedIds.Contains(version.Id) && preview.Format == DocumentPreviewFormat.Pdf && package.PdfTitleBlockSnapshot is { Enabled: true })
            { updated.Add(version with { Preview = preview }); continue; }
            await connection.ExecuteAsync(new CommandDefinition(
                $"""
                UPDATE document_version
                SET preview_format=@Format,preview_storage_relative_path=@Path,preview_file_length=@Length,
                    preview_sha256=@Sha256,preview_source_sha256=@SourceSha256
                WHERE id=@VersionId AND {versionScope}
                """,
                new
                {
                    VersionId = version.Id,
                    PackageId = releasePackageId,
                    ReusedIds = reusedIds,
                    Format = preview.Format.ToString(),
                    Path = preview.StorageRelativePath,
                    Length = preview.FileLength,
                    Sha256 = preview.Sha256,
                    SourceSha256 = preview.SourceSha256
                }, cancellationToken: cancellationToken));
            updated.Add(version with { Preview = preview });
        }
        if (package.PdfTitleBlockSnapshot is { Enabled: true })
        {
            var artifacts = pdfArtifacts;
            foreach (var version in updated.Where(v => v.Preview?.Format == DocumentPreviewFormat.Pdf)) artifacts[version.DocumentId] = version.Preview!;
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE release_package SET pdf_delivery_artifacts_json=@Artifacts WHERE id=@Id",
                new { Id = package.Id, Artifacts = JsonSerializer.Serialize(artifacts, jsonOptions) }, cancellationToken: cancellationToken));
        }
        return updated;
    }

    public async Task AttachWorkVersionPreviewAsync(Guid documentId, Guid versionId, DocumentPreviewArtifact preview, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE document_version SET preview_format=@Format,preview_storage_relative_path=@Path,preview_file_length=@Length,preview_sha256=@Sha256,preview_source_sha256=@SourceSha256 WHERE id=@VersionId AND document_id=@DocumentId AND version_status='Work' AND sha256=@SourceSha256",
            new { VersionId = versionId, DocumentId = documentId, Format = preview.Format.ToString(), Path = preview.StorageRelativePath,
                Length = preview.FileLength, preview.Sha256, preview.SourceSha256 }, cancellationToken: ct));
        if (rows != 1) throw new PdmConflictException("工作预览与存档源版本不一致，未修改图档或正式预览。");
    }

    private static async Task<RevisionLabel> NextWorkRevisionAsync(DbConnection connection, DbTransaction transaction, LockedDocumentRow document, CancellationToken cancellationToken)
    {
        var current = RevisionLabel.Parse(document.RevisionLabel);
        var versionCount = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM document_version WHERE document_id=@DocumentId", new { DocumentId = document.Id }, transaction, cancellationToken: cancellationToken));
        return versionCount == 0 && !current.IsReleased ? RevisionLabel.InitialWork() : current.NextWork();
    }

    private static DocumentVersion CreateVersion(Guid documentId, RevisionLabel revision, string actor, DocumentVersionCommit commit, DateTimeOffset now, DocumentVersionStatus status) =>
        new(Guid.NewGuid(), documentId, revision, status, commit.File.RelativePath, commit.File.Length, commit.File.Sha256, actor, now, commit.ChangeNote,
            commit.Properties, commit.ReferenceSnapshot.Root, commit.MechanicalBomSnapshot, commit.ElectricalBomSnapshot,
            commit.SourceVersionId, commit.SourceDescription, null, null)
        { ChangeKind = commit.ChangeKind };

    private async Task InsertReferenceSnapshotAsync(DbConnection connection, DbTransaction transaction, CadReferenceSnapshot snapshot, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO reference_snapshot(id,project_id,root_document_id,captured_at,captured_by,sha256,root_json) VALUES(@Id,@ProjectId,@RootDocumentId,@CapturedAt,@CapturedBy,@Sha256,@RootJson)",
            new { Id = snapshot.SnapshotId, snapshot.ProjectId, snapshot.RootDocumentId, CapturedAt = snapshot.CapturedAt.UtcDateTime, snapshot.CapturedBy, snapshot.Sha256, RootJson = JsonSerializer.Serialize(snapshot.Root, jsonOptions) }, transaction, cancellationToken: cancellationToken));

    private sealed class WorkingReferenceVersionRow
    {
        public Guid DocumentId { get; set; }
        public string Revision { get; set; } = "";
        public string RootJson { get; set; } = "";
    }

    private async Task RefreshWorkingReferenceRootsAsync(MySqlConnection connection, DbTransaction transaction,
        Guid projectId, string actor, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var rows = (await connection.QueryAsync<ReferenceSnapshotRow>(new CommandDefinition(
            "SELECT rs.id,rs.project_id,rs.root_document_id,rs.captured_at,rs.captured_by,rs.sha256,rs.root_json "
            + "FROM project_reference_roots roots JOIN reference_snapshot rs ON rs.id=roots.reference_snapshot_id WHERE roots.project_id=@ProjectId",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken))).ToArray();
        if (rows.Length == 0) return;
        var latest = await connection.QueryAsync<WorkingReferenceVersionRow>(new CommandDefinition(
            "SELECT v.document_id DocumentId,v.revision_label Revision,v.reference_snapshot_json RootJson "
            + "FROM document d JOIN document_version v ON v.id=(SELECT id FROM document_version WHERE document_id=d.id ORDER BY created_at DESC LIMIT 1) "
            + "WHERE d.project_id=@ProjectId AND d.deleted_at IS NULL AND d.purged_at IS NULL",
            new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
        var current = latest.ToDictionary(row => row.DocumentId, row =>
            (JsonSerializer.Deserialize<DocumentReferenceNode>(row.RootJson, jsonOptions)
                ?? throw new InvalidDataException("当前图档结构记录无法读取。")) with { Revision = RevisionLabel.Parse(row.Revision) });
        var nativeIndexes = await ListNativeReferenceIndexesCoreAsync(connection, transaction, projectId, cancellationToken);
        foreach (var row in rows)
        {
            var root = JsonSerializer.Deserialize<DocumentReferenceNode>(row.RootJson, jsonOptions)
                ?? throw new InvalidDataException("当前项目结构无法读取。");
            var original = new CadReferenceSnapshot(row.Id, row.ProjectId, row.RootDocumentId, AsUtc(row.CapturedAt), row.CapturedBy, root, row.Sha256);
            var refreshed = WorkingReferenceTree.Refresh(original, current, at, actor, nativeIndexes);
            if (refreshed.SnapshotId == original.SnapshotId) continue;
            await InsertReferenceSnapshotAsync(connection, transaction, refreshed, cancellationToken);
            await SetProjectReferenceRootAsync(connection, transaction, refreshed, cancellationToken);
        }
    }

    private async Task SetProjectReferenceRootAsync(DbConnection connection, DbTransaction transaction, CadReferenceSnapshot snapshot, CancellationToken cancellationToken)
    {
        // Serialize root membership and the aggregate snapshot within the check-in transaction.
        _ = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT id FROM project WHERE id=@ProjectId FOR UPDATE", new { snapshot.ProjectId }, transaction,
            cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO project_reference_roots(project_id,root_document_id,reference_snapshot_id,updated_at)
            VALUES(@ProjectId,@RootDocumentId,@SnapshotId,@UpdatedAt)
            ON DUPLICATE KEY UPDATE reference_snapshot_id=VALUES(reference_snapshot_id),updated_at=VALUES(updated_at)
            """, new { snapshot.ProjectId, snapshot.RootDocumentId, snapshot.SnapshotId,
                UpdatedAt = snapshot.CapturedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        // Sort only identifiers: including root_json in a MySQL filesort can exhaust
        // sort_buffer_size even for a single large assembly snapshot.
        var memberIds = (await connection.QueryAsync<Guid>(new CommandDefinition(
            """
            SELECT roots.reference_snapshot_id
            FROM project_reference_roots roots
            JOIN document d ON d.id=roots.root_document_id
            WHERE roots.project_id=@ProjectId AND d.deleted_at IS NULL AND d.purged_at IS NULL
            ORDER BY d.file_name, d.id
            """, new { snapshot.ProjectId }, transaction, cancellationToken: cancellationToken))).ToArray();
        var members = (await connection.QueryAsync<ReferenceSnapshotRow>(new CommandDefinition(
            """
            SELECT id,project_id,root_document_id,captured_at,captured_by,sha256,root_json
            FROM reference_snapshot WHERE id IN @Ids
            """, new { Ids = memberIds }, transaction, cancellationToken: cancellationToken))).ToDictionary(member => member.Id);
        CadReferenceSnapshot? aggregate = null;
        foreach (var id in memberIds)
        {
            var member = members[id];
            var root = JsonSerializer.Deserialize<DocumentReferenceNode>(member.RootJson, jsonOptions)
                ?? throw new InvalidDataException("装配体引用快照损坏，未更新项目结构。");
            aggregate = ProjectReferenceForest.Merge(aggregate, new CadReferenceSnapshot(member.Id, member.ProjectId,
                member.RootDocumentId, AsUtc(member.CapturedAt), member.CapturedBy, root, member.Sha256));
        }
        aggregate ??= snapshot;
        if (aggregate.SnapshotId != snapshot.SnapshotId)
            await InsertReferenceSnapshotAsync(connection, transaction, aggregate, cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO project_reference_root(project_id, reference_snapshot_id, updated_at)
            VALUES(@ProjectId, @ReferenceSnapshotId, @UpdatedAt)
            ON DUPLICATE KEY UPDATE
                reference_snapshot_id = VALUES(reference_snapshot_id),
                updated_at = VALUES(updated_at)
            """,
            new
            {
                aggregate.ProjectId,
                ReferenceSnapshotId = aggregate.SnapshotId,
                UpdatedAt = aggregate.CapturedAt.UtcDateTime
            },
            transaction,
            cancellationToken: cancellationToken));
    }

    private async Task InsertVersionAsync(DbConnection connection, DbTransaction transaction, DocumentVersion version, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO document_version(id,document_id,drawing_version_number,revision_label,version_status,change_kind,storage_relative_path,file_length,sha256,comment,property_snapshot_json,reference_snapshot_json,mechanical_bom_snapshot_json,electrical_bom_snapshot_json,source_version_id,source_description,approval_task_id,release_package_id,preview_format,preview_storage_relative_path,preview_file_length,preview_sha256,preview_source_sha256,created_by,created_at)
            VALUES(@Id,@DocumentId,@DrawingVersionNumber,@Revision,@Status,@ChangeKind,@Path,@Length,@Sha256,@Comment,@Properties,@Reference,@Mechanical,@Electrical,@SourceVersionId,@SourceDescription,@ApprovalTaskId,@ReleasePackageId,@PreviewFormat,@PreviewPath,@PreviewLength,@PreviewSha256,@PreviewSourceSha256,@CreatedBy,@CreatedAt)
            """,
            new { version.Id, version.DocumentId, version.DrawingVersionNumber, Revision = version.Revision.Display, Status = version.Status.ToString(), ChangeKind = version.ChangeKind.ToString(), Path = version.StorageRelativePath, Length = version.FileLength, version.Sha256, Comment = version.ChangeNote,
                Properties = JsonSerializer.Serialize(version.PropertySnapshot, jsonOptions), Reference = JsonSerializer.Serialize(version.ReferenceSnapshot, jsonOptions), Mechanical = JsonSerializer.Serialize(version.MechanicalBomSnapshot, jsonOptions), Electrical = JsonSerializer.Serialize(version.ElectricalBomSnapshot, jsonOptions),
                version.SourceVersionId, version.SourceDescription, version.ApprovalTaskId, version.ReleasePackageId,
                PreviewFormat = version.Preview?.Format.ToString(), PreviewPath = version.Preview?.StorageRelativePath,
                PreviewLength = version.Preview?.FileLength, PreviewSha256 = version.Preview?.Sha256, PreviewSourceSha256 = version.Preview?.SourceSha256,
                version.CreatedBy, CreatedAt = version.CreatedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));

    private async Task<DocumentVersion?> FindDocumentVersionAsync(DbConnection connection, DbTransaction? transaction, Guid documentId, Guid versionId, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<DocumentVersionRow>(new CommandDefinition(VersionSelect + " WHERE document_id=@DocumentId AND id=@VersionId", new { DocumentId = documentId, VersionId = versionId }, transaction, cancellationToken: cancellationToken));
        return row is null ? null : MapDocumentVersion(row);
    }

    private static async Task<LockedDocumentRow> LockDocumentAsync(DbConnection connection, DbTransaction transaction, Guid documentId, CancellationToken cancellationToken) =>
        await connection.QuerySingleOrDefaultAsync<LockedDocumentRow>(new CommandDefinition("SELECT id,kind,lifecycle_state,revision_label,checked_out_by,checkout_session_id,row_version FROM document WHERE id=@DocumentId FOR UPDATE", new { DocumentId = documentId }, transaction, cancellationToken: cancellationToken))
        ?? throw new PdmNotFoundException("图档不存在。");

    private DocumentVersion MapDocumentVersion(DocumentVersionRow row) => new(
        row.Id, row.DocumentId, RevisionLabel.Parse(row.RevisionLabel), Enum.Parse<DocumentVersionStatus>(row.VersionStatus), row.StorageRelativePath, row.FileLength, row.Sha256, row.CreatedBy,
        new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc)), row.Comment ?? string.Empty,
        JsonSerializer.Deserialize<Dictionary<string, string?>>(row.PropertySnapshotJson, jsonOptions) ?? new(),
        JsonSerializer.Deserialize<DocumentReferenceNode>(row.ReferenceSnapshotJson, jsonOptions) ?? throw new InvalidDataException("版本引用树快照损坏。"),
        JsonSerializer.Deserialize<List<BomItem>>(row.MechanicalBomSnapshotJson, jsonOptions) ?? [],
        JsonSerializer.Deserialize<List<BomItem>>(row.ElectricalBomSnapshotJson, jsonOptions) ?? [],
        row.SourceVersionId, row.SourceDescription, row.ApprovalTaskId, row.ReleasePackageId,
        string.IsNullOrWhiteSpace(row.PreviewFormat)
            ? null
            : new DocumentPreviewArtifact(
                Enum.Parse<DocumentPreviewFormat>(row.PreviewFormat),
                row.PreviewStorageRelativePath ?? throw new InvalidDataException("版本预览路径缺失。"),
                row.PreviewFileLength ?? throw new InvalidDataException("版本预览大小缺失。"),
                row.PreviewSha256 ?? throw new InvalidDataException("版本预览SHA-256缺失。"),
                row.PreviewSourceSha256 ?? throw new InvalidDataException("版本预览源SHA-256缺失。")))
    { ChangeKind = ParseChangeKind(row.ChangeKind), DrawingVersionNumber = row.DrawingVersionNumber, LatestPublishedVersion = row.LatestPublishedVersion ?? "未发布" };

    private static DocumentVersionChangeKind ParseChangeKind(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Enum.TryParse<DocumentVersionChangeKind>(value, true, out var parsed)
            ? parsed
            : DocumentVersionChangeKind.Content;

    private const string VersionSelect = "SELECT id,document_id,drawing_version_number,revision_label,version_status,change_kind,storage_relative_path,file_length,sha256,comment,property_snapshot_json,reference_snapshot_json,mechanical_bom_snapshot_json,electrical_bom_snapshot_json,source_version_id,source_description,approval_task_id,release_package_id,preview_format,preview_storage_relative_path,preview_file_length,preview_sha256,preview_source_sha256,created_by,created_at,(SELECT published.revision_label FROM document_version published JOIN release_package package ON package.id=published.release_package_id WHERE published.document_id=document_version.document_id AND published.version_status='Released' AND package.state='Published' ORDER BY published.revision_label DESC LIMIT 1) latest_published_version FROM document_version";

    private sealed class LockedDocumentRow { public Guid Id { get; init; } public string Kind { get; init; } = string.Empty; public string LifecycleState { get; init; } = string.Empty; public string RevisionLabel { get; init; } = string.Empty; public string? CheckedOutBy { get; init; } public Guid? CheckoutSessionId { get; init; } public long RowVersion { get; init; } }
    private sealed class LatestVersionFingerprintRow
    {
        public Guid Id { get; init; }
        public string ReferenceSnapshotJson { get; init; } = "{}";
        public string PropertySnapshotJson { get; init; } = "{}";
        public string Sha256 { get; init; } = string.Empty;
        public string? SourceFileSha256 { get; init; }
    }
    private sealed class PackagePublishRow
    {
        public Guid ProjectId { get; init; }
        public Guid? ReferenceSnapshotId { get; init; }
        public string State { get; init; } = string.Empty;
        public string NonStandardBomSnapshotJson { get; init; } = "[]";
        public string? VersionBindingsJson { get; init; }
    }
    private sealed class ReleasePreviewSourceRow
    {
        public Guid DocumentId { get; init; }
        public Guid SourceVersionId { get; init; }
        public string RevisionLabel { get; init; } = string.Empty;
        public string DrawingNumber { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
        public string StorageRelativePath { get; init; } = string.Empty;
        public long FileLength { get; init; }
        public string Sha256 { get; init; } = string.Empty;
        public string PropertySnapshotJson { get; init; } = "{}";
    }
    private sealed class DocumentVersionRow
    {
        public string? LatestPublishedVersion { get; init; }
        public int? DrawingVersionNumber { get; init; }
        public Guid Id { get; init; } public Guid DocumentId { get; init; } public string RevisionLabel { get; init; } = string.Empty; public string VersionStatus { get; init; } = string.Empty; public string? ChangeKind { get; init; }
        public string StorageRelativePath { get; init; } = string.Empty; public long FileLength { get; init; } public string Sha256 { get; init; } = string.Empty; public string? Comment { get; init; }
        public string PropertySnapshotJson { get; init; } = "{}"; public string ReferenceSnapshotJson { get; init; } = "{}"; public string MechanicalBomSnapshotJson { get; init; } = "[]"; public string ElectricalBomSnapshotJson { get; init; } = "[]";
        public Guid? SourceVersionId { get; init; } public string? SourceDescription { get; init; } public Guid? ApprovalTaskId { get; init; } public Guid? ReleasePackageId { get; init; }
        public string? PreviewFormat { get; init; } public string? PreviewStorageRelativePath { get; init; } public long? PreviewFileLength { get; init; } public string? PreviewSha256 { get; init; } public string? PreviewSourceSha256 { get; init; }
        public string CreatedBy { get; init; } = string.Empty; public DateTime CreatedAt { get; init; }
    }
    private sealed class ProductionDrawingProjectRow
    {
        public Guid Id { get; init; }
        public string Code { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string? Division { get; init; }
        public string? ProjectManager { get; init; }
    }
}
