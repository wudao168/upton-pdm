using System.Data.Common;
using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository
{
    // Called under gate before a package starts holding locks, including a frozen retry.
    private void ValidateReviewSelection(ReleasePackage package, ReleasePackage? expectedPackage)
    {
        if (expectedPackage is not null && !ReferenceEquals(expectedPackage, package))
            throw new PdmConflictException("发布草稿已变化，请刷新后核对本次发布范围。");
        var scope = BomReleaseLock.From(package);
        PdmWorkflowService.RequireReviewScopeAvailable(package, packages.Values
            .Where(other => other.ProjectId == package.ProjectId && BomReleaseLock.ActiveStates.Contains(other.State))
            .Select(BomReleaseLock.From));
        if (scope.ItemIds.Count > 0)
            PdmWorkflowService.RequireFrozenSelection(package, bomItems
                .Where(row => row.ProjectId == package.ProjectId && scope.ItemIds.Contains(row.Id)).ToArray(), raw: true);
        foreach (var id in PdmWorkflowService.ReviewVersions(package).Keys)
        {
            if (!bomVersions.TryGetValue(id, out var version) || version.ProjectId != package.ProjectId
                || bomVersions.Values.Any(newer => newer.ProjectId == package.ProjectId && newer.Kind == version.Kind
                    && newer.State == BomVersionState.Released && newer.VersionNumber > version.VersionNumber))
                throw new PdmConflictException("本次发布的BOM版本不存在或已有更新的正式版，请重新核对并保存草稿。");
        }
    }

    private void ChangeReviewVersions(ReleasePackage package, string actor, bool submitting)
    {
        foreach (var (id, snapshot) in PdmWorkflowService.ReviewVersions(package))
        {
            if (!bomVersions.TryGetValue(id, out var version)) continue;
            if (submitting && version.State is BomVersionState.Draft or BomVersionState.Obsolete)
                bomVersions[id] = version with { State = BomVersionState.InReview, Items = snapshot,
                    UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() };
            if (!submitting && version.State == BomVersionState.InReview)
            {
                var hasDraft = bomVersions.Values.Any(other => other.ProjectId == package.ProjectId
                    && other.Kind == version.Kind && other.State == BomVersionState.Draft);
                bomVersions[id] = version with { State = hasDraft ? BomVersionState.Obsolete : BomVersionState.Draft,
                    UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() };
            }
        }
    }
}

public sealed partial class MySqlPdmRepository
{
    private async Task RestoreWorkDraftAsync(DbConnection connection, DbTransaction transaction,
        ReleasePackage package, ReleaseDraftRestore restore, CancellationToken ct)
    {
        var version = restore.Expected;
        var kind = version.Kind.ToString();
        var rows = await ReadBomRowsAsync(connection, package.ProjectId, [kind], ct, transaction);
        restore.Verify(package, rows.Select(MapBomItem));
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE bom_version SET snapshot_json=@Snapshot,change_number=NULL,change_reason=NULL,
                effective_serial_from=NULL,effective_serial_to=NULL,validation_rule_snapshot_json=NULL,
                updated_by=@Actor,updated_at=@Now,row_version=row_version+1
            WHERE id=@Id AND project_id=@ProjectId AND bom_kind=@Kind AND state='Draft'
                AND change_number=@ChangeNumber AND updated_at=@ExpectedTime
            """,
            new { version.Id, package.ProjectId, Kind = kind, package.ChangeNumber, ExpectedTime = version.UpdatedAt.UtcDateTime,
                Snapshot = JsonSerializer.Serialize(restore.Items, jsonOptions), restore.Actor, Now = timeProvider.GetUtcNow().UtcDateTime },
            transaction, cancellationToken: ct));
        if (affected != 1) throw new PdmConflictException("BOM工作版本已变化，请刷新后重试。");
    }

    private static Task LockReleaseProjectAsync(DbConnection connection, DbTransaction transaction,
        Guid id, CancellationToken ct, bool task = false) =>
        connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            task
                ? "SELECT id FROM project WHERE id=(SELECT p.project_id FROM release_package p JOIN approval_task t ON p.id=t.release_package_id WHERE t.id=@Id) FOR UPDATE"
                : "SELECT id FROM project WHERE id=(SELECT project_id FROM release_package WHERE id=@Id) FOR UPDATE",
            new { Id = id }, transaction, cancellationToken: ct));

    // Project lock is acquired before the release row, as for all working BOM writers.
    private static async Task ValidateReviewSelectionAsync(DbConnection connection, DbTransaction transaction,
        ReleasePackage package, CancellationToken ct)
    {
        var scope = BomReleaseLock.From(package);
        if (scope.ItemIds.Count > 0)
        {
            var rows = await connection.QueryAsync<BomRow>(new CommandDefinition(
                """
                SELECT b.* FROM bom_item b WHERE b.project_id=@ProjectId AND b.id IN @Ids FOR UPDATE
                """, new { package.ProjectId, Ids = scope.ItemIds.ToArray() }, transaction, cancellationToken: ct));
            PdmWorkflowService.RequireFrozenSelection(package, rows.Select(MapBomItem).ToArray(), raw: true);
        }
        var versionIds = PdmWorkflowService.ReviewVersions(package).Keys.ToArray();
        if (versionIds.Length == 0 && scope.ItemIds.Count == 0) return;
        PdmWorkflowService.RequireReviewScopeAvailable(package, await ReadBomLocksAsync(connection, [package.ProjectId], ct, transaction));
        if (versionIds.Length == 0) return;
        var versions = (await connection.QueryAsync<Guid>(new CommandDefinition(
            """
            SELECT v.id FROM bom_version v
            LEFT JOIN bom_version newer ON newer.project_id=v.project_id AND newer.bom_kind=v.bom_kind
                AND newer.state='Released' AND newer.version_number>v.version_number
            WHERE v.project_id=@ProjectId AND v.id IN @Ids AND newer.id IS NULL FOR UPDATE
            """, new { package.ProjectId, Ids = versionIds }, transaction, cancellationToken: ct))).AsList();
        if (versions.Count != versionIds.Length)
            throw new PdmConflictException("本次发布的BOM版本不存在或已有更新的正式版，请重新核对并保存草稿。");
    }

    private async Task ChangeReviewVersionsAsync(DbConnection connection, DbTransaction transaction,
        ReleasePackage package, string actor, bool submitting, CancellationToken ct)
    {
        var versions = PdmWorkflowService.ReviewVersions(package);
        if (versions.Count == 0) return;
        if (submitting)
        {
            foreach (var (id, snapshot) in versions)
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE bom_version SET state='InReview',snapshot_json=@Snapshot,
                        updated_by=@Actor,updated_at=UTC_TIMESTAMP(6),row_version=row_version+1
                    WHERE project_id=@ProjectId AND id=@Id AND state IN ('Draft','Obsolete')
                    """, new { package.ProjectId, Id = id, Snapshot = JsonSerializer.Serialize(snapshot, jsonOptions), Actor = actor },
                    transaction, cancellationToken: ct));
            return;
        }
        // Keep a newer working draft intact. Never turn two revisions into simultaneous drafts.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE bom_version owned
            LEFT JOIN bom_version working ON working.project_id=owned.project_id AND working.bom_kind=owned.bom_kind
                AND working.state='Draft' AND working.id<>owned.id
            SET owned.state=IF(working.id IS NULL,'Draft','Obsolete'),owned.updated_by=@Actor,
                owned.updated_at=UTC_TIMESTAMP(6),owned.row_version=owned.row_version+1
            WHERE owned.project_id=@ProjectId AND owned.id IN @Ids AND owned.state='InReview'
            """, new { package.ProjectId, Ids = versions.Keys.ToArray(), Actor = actor }, transaction, cancellationToken: ct));
    }
}
