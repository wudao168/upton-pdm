using System.Data;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlProjectFileRepository
{
    private const string GalleryPinsJoin = " LEFT JOIN project_gallery_pin gp ON gp.project_id=@Project AND gp.file_id=f.id";
    private const string GalleryFileScope = """
         WHERE f.root_project_id=@Root AND f.folder_id IN @Folders AND f.reset_snapshot_id IS NULL AND f.deleted_at IS NULL AND f.download_only=0
           AND LOCATE('.',f.file_name)>0 AND LOWER(SUBSTRING_INDEX(f.file_name,'.',-1)) IN @Extensions
        """;
    private const string GalleryFiles = GalleryFileScope + " AND v.id IS NOT NULL";
    private const string GalleryFileTimeLimit = " AND f.created_at<=@AsOf AND f.updated_at<=@AsOf";
    private const string GalleryTimeLimit = GalleryFileTimeLimit + " AND v.uploaded_at<=@AsOf";
    private const string GalleryListScope = GalleryFileScope + GalleryFileTimeLimit + """
         AND EXISTS (SELECT 1 FROM project_file_version existing WHERE existing.project_file_id=f.id)
         AND NOT EXISTS (SELECT 1 FROM project_file_version newer WHERE newer.project_file_id=f.id AND newer.uploaded_at>@AsOf)
        """;

    public async Task<ProjectGalleryFilePage> ListGalleryMediaAsync(Guid projectId, Guid rootProjectId, Guid[] folderIds, string[] extensions,
        long offset, int limit, DateTimeOffset selectionAsOf, CancellationToken cancellationToken)
    {
        const string count = "SELECT COUNT(*) FROM project_file f" + GalleryListScope + ";";
        // Resolve the latest-version data only for the rows on this page.
        const string selected = "SELECT f.id,gp.pin_sequence,f.updated_at FROM project_file f" + GalleryPinsJoin + GalleryListScope
            + " ORDER BY gp.pin_sequence DESC,f.updated_at DESC,f.id DESC LIMIT @Limit OFFSET @Offset";
        const string page = "SELECT " + FileVersionColumns + ",picked.pin_sequence gallery_pin_sequence FROM (" + selected
            + ") picked INNER JOIN project_file f ON f.id=picked.id" + CurrentVersionJoin
            + " ORDER BY picked.pin_sequence DESC,picked.updated_at DESC,picked.id DESC;";
        await using var connection = await OpenAsync(cancellationToken);
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(count + page,
            new { Project = projectId, Root = rootProjectId, Folders = folderIds, Extensions = extensions, Offset = offset, Limit = limit, AsOf = selectionAsOf.UtcDateTime },
            cancellationToken: cancellationToken));
        var total = await results.ReadSingleAsync<int>();
        var rows = (await results.ReadAsync<GalleryFileRow>()).ToArray();
        return new(rows.Select(row => Map(row)!).ToArray(), total)
        {
            PinnedFileIds = rows.Where(row => row.GalleryPinSequence.HasValue).Select(row => row.Id).ToHashSet()
        };
    }

    public async Task<ProjectGalleryBatchResult> ApplyGalleryBatchAsync(ProjectGalleryBatch batch, string actor, UserRole role, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await ApplyGalleryBatchOnceAsync(batch, actor, cancellationToken); }
            catch (MySqlException error) when (attempt < 2 && error.Number is 1205 or 1213)
            { await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), cancellationToken); }
        }
    }

    private async Task<ProjectGalleryBatchResult> ApplyGalleryBatchOnceAsync(ProjectGalleryBatch batch, string actor, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var scope = new { Project = batch.ProjectId, Root = batch.RootProjectId };
        // Files may be shared by related project folders. Serialize batches for the same root.
        if (await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT id FROM project WHERE id=@Root AND is_active=1 FOR UPDATE", scope, transaction, cancellationToken: ct)) is null
            || await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT id FROM project WHERE id=@Project AND COALESCE(root_project_id,id)=@Root AND is_active=1", scope, transaction, cancellationToken: ct)) is null)
            throw new PdmNotFoundException("项目不存在或已停用。");

        var fingerprint = batch.OperationId.HasValue ? batch.Fingerprint() : null;
        if (batch.OperationId is Guid operationId)
        {
            var receipt = await connection.QuerySingleOrDefaultAsync<GalleryReceipt>(new CommandDefinition(
                "SELECT actor,request_hash,matched,changed,skipped FROM project_gallery_batch_receipt WHERE project_id=@Project AND operation_id=@OperationId",
                new { scope.Project, OperationId = operationId }, transaction, cancellationToken: ct));
            if (receipt is not null)
            {
                if (!string.Equals(receipt.Actor, actor, StringComparison.OrdinalIgnoreCase) || receipt.RequestHash != fingerprint)
                    throw new PdmConflictException("该图库操作编号已使用，请重新选择后提交。");
                return new(receipt.Matched, receipt.Changed, receipt.Skipped);
            }
        }

        var liveFolders = await connection.QueryAsync<GalleryFolderRow>(new CommandDefinition("""
            SELECT id,parent_folder_id,target_project_id,folder_key,is_system,purpose FROM project_folder
            WHERE root_project_id=@Root FOR SHARE
            """, scope, transaction, cancellationToken: ct));
        var folders = GalleryFoldersStillInScope(liveFolders, batch);
        var allowed = batch.ActionFolders.ToHashSet();
        var selected = folders.Length == 0 ? [] : await LockGallerySelectionAsync(connection, transaction, batch, folders, ct);
        var matched = selected.Where(row => allowed.Contains(row.FolderId)).ToArray();
        var changed = matched.Where(row => batch.Action switch
        {
            ProjectGalleryAction.Pin => row.PinSequence is null,
            ProjectGalleryAction.Unpin => row.PinSequence.HasValue,
            _ => true
        }).OrderBy(row => row.UpdatedAt).ThenBy(row => row.Id).Select(row => row.Id).ToArray();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        foreach (var ids in changed.Chunk(500))
        {
            var args = new { scope.Project, Ids = ids, Actor = actor, Now = now };
            var affected = await connection.ExecuteAsync(new CommandDefinition(batch.Action switch
            {
                ProjectGalleryAction.Pin => """
                    INSERT INTO project_gallery_pin(project_id,file_id,pinned_by,pinned_at)
                    SELECT @Project,f.id,@Actor,@Now FROM project_file f WHERE f.id IN @Ids ORDER BY f.updated_at,f.id
                    """,
                ProjectGalleryAction.Unpin => "DELETE FROM project_gallery_pin WHERE project_id=@Project AND file_id IN @Ids",
                _ => RecycleFileUpdate + " WHERE id IN @Ids AND deleted_at IS NULL"
            }, args, transaction, cancellationToken: ct));
            if (affected != ids.Length) throw new PdmConflictException("图库文件已变化，请刷新后重试。");
            if (batch.Action == ProjectGalleryAction.Recycle)
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json)
                    SELECT UUID_TO_BIN(UUID()),@Now,@Actor,'project.file.delete','ProjectFile',LOWER(BIN_TO_UUID(f.id)),
                        JSON_OBJECT('detail',CONCAT('删除项目文件：',f.file_name)) FROM project_file f WHERE f.id IN @Ids
                    """, args, transaction, cancellationToken: ct));
        }

        var result = new ProjectGalleryBatchResult(matched.Length, changed.Length, (batch.FileIds?.Length ?? selected.Length) - matched.Length);
        if (batch.OperationId.HasValue)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM project_gallery_batch_receipt WHERE project_id=@Project AND committed_at<@Cutoff LIMIT 100;
                INSERT INTO project_gallery_batch_receipt(project_id,operation_id,actor,request_hash,matched,changed,skipped,committed_at)
                VALUES(@Project,@OperationId,@Actor,@Fingerprint,@Matched,@Changed,@Skipped,@Now)
                """, new { scope.Project, batch.OperationId, Actor = actor, Fingerprint = fingerprint, result.Matched, result.Changed, result.Skipped, Now = now, Cutoff = now.AddDays(-2) },
                transaction, cancellationToken: ct));
        }
        await transaction.CommitAsync(ct);
        return result;
    }

    private static async Task<GalleryTargetRow[]> LockGallerySelectionAsync(MySqlConnection connection, MySqlTransaction transaction,
        ProjectGalleryBatch batch, Guid[] folders, CancellationToken ct)
    {
        var sql = "SELECT f.id,f.folder_id,f.updated_at,gp.pin_sequence FROM project_file f" + CurrentVersionJoin + GalleryPinsJoin + GalleryFiles;
        sql += batch.FileIds is null ? GalleryTimeLimit : " AND f.id IN @FileIds";
        if (batch.ExcludedIds.Length > 0) sql += " AND f.id NOT IN @ExcludedIds";
        sql += " ORDER BY f.id FOR UPDATE OF f";
        return (await connection.QueryAsync<GalleryTargetRow>(new CommandDefinition(sql,
            new { Project = batch.ProjectId, Root = batch.RootProjectId, Folders = folders, batch.Extensions, batch.FileIds, batch.ExcludedIds, AsOf = batch.SelectionAsOf?.UtcDateTime },
            transaction, cancellationToken: ct))).ToArray();
    }

    private static Guid[] GalleryFoldersStillInScope(IEnumerable<GalleryFolderRow> rows, ProjectGalleryBatch batch)
    {
        var all = rows.ToArray();
        var root = all.FirstOrDefault(row => row.IsSystem && row.FolderKey == ProjectGalleryMedia.FolderKey);
        if (root is null) return [];
        var children = all.ToLookup(row => row.ParentFolderId);
        var stable = new HashSet<Guid>();
        var pending = new Queue<GalleryFolderRow>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var row))
        {
            if (row.Purpose != ProjectFolderPurpose.Standard || row.TargetProjectId is Guid target && target != batch.ProjectId
                || !batch.FolderParents.TryGetValue(row.Id, out var parent) || parent != row.ParentFolderId || !stable.Add(row.Id)) continue;
            foreach (var child in children[row.Id]) pending.Enqueue(child);
        }
        return batch.VisibleFolders.Where(stable.Contains).ToArray();
    }

    private sealed class GalleryFileRow : ProjectFileRow { public long? GalleryPinSequence { get; init; } }
    private sealed class GalleryTargetRow
    {
        public Guid Id { get; init; }
        public Guid FolderId { get; init; }
        public DateTime UpdatedAt { get; init; }
        public long? PinSequence { get; init; }
    }
    private sealed class GalleryReceipt
    {
        public string Actor { get; init; } = "";
        public string RequestHash { get; init; } = "";
        public int Matched { get; init; }
        public int Changed { get; init; }
        public int Skipped { get; init; }
    }
    private sealed class GalleryFolderRow
    {
        public Guid Id { get; init; }
        public Guid? ParentFolderId { get; init; }
        public Guid? TargetProjectId { get; init; }
        public string FolderKey { get; init; } = "";
        public bool IsSystem { get; init; }
        public ProjectFolderPurpose Purpose { get; init; }
    }
}
