using System.Data.Common;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    private static readonly ProjectReferenceCountsCache ReferenceCounts = new();
    private static readonly ProjectCountFingerprintCache CountFingerprints = new();
    private const int MaxSnapshotReaders = 4;
    private static readonly SemaphoreSlim SnapshotReaders = new(MaxSnapshotReaders);
    private async Task<IReadOnlyDictionary<Guid, (int All, int Model, int Drawing)>> LoadReferenceDocumentCountsAsync(
        DbConnection connection, DbTransaction? transaction, ProjectRow[] projects, CancellationToken cancellationToken, bool fullList)
    {
        var watch = Stopwatch.StartNew();
        var familyIds = projects.Select(project => project.RootProjectId ?? project.ParentProjectId ?? project.Id).Distinct().ToArray();
        // 先限定家族，再按项目读取有效图档。全量列表也复用覆盖索引，避免按回收状态扫描后逐行回表。
        var singleFamily = familyIds.Length == 1;
        var familyFilter = singleFamily
            ? """
                (p.root_project_id IN @FamilyIds OR (p.root_project_id IS NULL AND p.parent_project_id IN @FamilyIds)
                  OR (p.root_project_id IS NULL AND p.parent_project_id IS NULL AND p.id IN @FamilyIds))
                """
            : "COALESCE(p.root_project_id,p.parent_project_id,p.id) IN @FamilyIds";
        // 统计信息变化时 MySQL 可能改选需要逐行回表的来源指纹索引。使用可忽略的提示，兼容尚未应用 254 的库。
        var documentRows = await connection.QueryAsync<ProjectCountFamily.DocumentRow>(new CommandDefinition(
            $"""
            SELECT /*+ JOIN_INDEX(d ix_document_project_active_counts) */
                COALESCE(p.root_project_id,p.parent_project_id,p.id) family_id, d.id, d.project_id, d.file_name, d.kind
            FROM project p STRAIGHT_JOIN document d ON d.project_id=p.id
            WHERE {familyFilter} AND d.deleted_at IS NULL AND d.purged_at IS NULL
            """, new { FamilyIds = familyIds }, transaction, cancellationToken: cancellationToken));
        var documentsMs = watch.ElapsedMilliseconds;
        var relationRows = await connection.QueryAsync<ProjectCountFamily.RelationRow>(new CommandDefinition(
            """
            SELECT COALESCE(p.root_project_id,p.parent_project_id,p.id) family_id, r.model_document_id, r.drawing_document_id
            FROM document_model_drawing_relation r INNER JOIN project p ON p.id=r.project_id
            WHERE COALESCE(p.root_project_id,p.parent_project_id,p.id) IN @FamilyIds
            """, new { FamilyIds = familyIds }, transaction, cancellationToken: cancellationToken));
        var relationsAtMs = watch.ElapsedMilliseconds;
        var snapshots = (await connection.QueryAsync<CountSnapshotRow>(new CommandDefinition(
            """
            SELECT current_root.project_id, snapshot.id, snapshot.sha256
            FROM project_reference_root current_root
            INNER JOIN reference_snapshot snapshot ON snapshot.id=current_root.reference_snapshot_id
            WHERE current_root.project_id IN @ProjectIds
            """, new { ProjectIds = projects.Select(project => project.Id).ToArray() }, transaction,
            cancellationToken: cancellationToken))).ToDictionary(row => row.ProjectId);
        var snapshotsAtMs = watch.ElapsedMilliseconds;
        // 在等待共用计算、解析或保存保护文件之前释放非事务连接。
        if (transaction is null) await connection.CloseAsync();
        var sqlMs = watch.ElapsedMilliseconds;
        var source = new MySqlConnectionStringBuilder(connectionString);
        var scope = $"{source.ConnectionProtocol}/{source.Server}:{source.Port}/{source.PipeName}/{source.Database}/{TenantContext.CompanyId}";
        var saved = transaction is null && countProtection is not null && !string.IsNullOrWhiteSpace(countCacheDirectory)
            ? new ProjectCountCheckpoint(countCacheDirectory, scope, countProtection, logger) : null;
        // 无快照的项目只需独立计数。家族内其他项目有快照时仍须包含它的图档和配套关系。
        var families = new Dictionary<Guid, ProjectCountFamily>();
        var cacheableFamilies = new HashSet<Guid>();
        foreach (var project in projects)
        {
            if (!snapshots.TryGetValue(project.Id, out var snapshot)) continue;
            var familyId = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
            if (!families.ContainsKey(familyId)) families.Add(familyId, new());
            if (transaction is null && !string.IsNullOrWhiteSpace(snapshot.Sha256)) cacheableFamilies.Add(familyId);
        }
        var standalone = new Dictionary<Guid, (int All, int Model, int Drawing)>();
        foreach (var row in documentRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = standalone.GetValueOrDefault(row.ProjectId);
            count.All++;
            if (row.Kind == nameof(DocumentKind.Drawing)) count.Drawing++;
            else count.Model++;
            standalone[row.ProjectId] = count;
            if (families.TryGetValue(row.FamilyId, out var family)) family.Documents.Add(row);
        }
        foreach (var row in relationRows)
            if (families.TryGetValue(row.FamilyId, out var family)) family.Relations.Add(row);
        var groupedMs = watch.ElapsedMilliseconds;
        var fingerprints = new Dictionary<Guid, ProjectCountCheckpoint.Fingerprint>();
        var fingerprintHits = 0;
        foreach (var id in cacheableFamilies)
        {
            fingerprints[id] = CountFingerprints.Resolve(families[id], scope, id, saved, cancellationToken, out var reused);
            if (reused) fingerprintHits++;
        }
        var fingerprintMisses = fingerprints.Count - fingerprintHits;
        var prepareMs = watch.ElapsedMilliseconds;
        var counts = new (int All, int Model, int Drawing)[projects.Length];
        var keys = new string?[projects.Length];
        int fetched = 0, restored = 0, unstable = 0;
        long bytes = 0, fetchMs = 0, parseMs = 0;
        var concurrency = transaction is not null || source.MaximumPoolSize <= 1 ? 1 : Math.Min(countParallelism, projects.Length);
        if (concurrency == 1)
        {
            for (var i = 0; i < projects.Length; i++) await CountAsync(i, cancellationToken);
        }
        else
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, projects.Length),
                new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken }, CountAsync);
        }
        var countMs = watch.ElapsedMilliseconds;
        // 仅完整项目列表刷新持久缓存。单项目、事务、取消或来源已变时不替换上一份。
        if (saved is not null && fullList && unstable == 0 && (fetched > 0 ||
            (restored > 0 && fingerprints.Values.Any(f => saved.FindFingerprint(f.Input) is null))))
        {
            var entries = new Dictionary<string, ProjectCountCheckpoint.Counts>();
            var attached = new HashSet<Guid>();
            for (var i = 0; i < keys.Length; i++)
            {
                if (keys[i] is not { } key) continue;
                var project = projects[i];
                var familyId = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
                entries[key] = new(counts[i].All, counts[i].Model, counts[i].Drawing)
                {
                    Family = attached.Add(familyId) ? fingerprints[familyId] : null
                };
            }
            await saved.SaveAsync(entries, cancellationToken);
        }
        var level = watch.ElapsedMilliseconds >= 1000 || restored > 0 || fetched > 1 ? LogLevel.Information : LogLevel.Debug;
        if (logger?.IsEnabled(level) == true)
            logger.Log(level, "项目图档统计共 {TotalMs}ms，项目 {Projects}，文档 {Documents}，关联 {Relations}，快照 {Snapshots}，" +
                "元数据 {SqlMs}ms（图档 {DocumentsMs}ms，配套关系 {RelationsMs}ms，快照标识 {SnapshotIdsMs}ms，释放连接 {CloseMs}ms），" +
                "索引与指纹 {PrepareMs}ms（分组 {GroupMs}ms，指纹 {FingerprintMs}ms，复用 {FingerprintHits}，重算 {FingerprintMisses}），统计含共享等待 {CountMs}ms，保存 {SaveMs}ms。" +
                "并发上限 {Parallelism}，缓存恢复 {Restored}，读取快照 {Fetched} 个 {Bytes} 字节，累计读取 {FetchMs}ms，累计解析统计 {ParseMs}ms。",
                watch.ElapsedMilliseconds, projects.Length, documentRows.Count(), relationRows.Count(), snapshots.Count,
                sqlMs, documentsMs, relationsAtMs - documentsMs, snapshotsAtMs - relationsAtMs, sqlMs - snapshotsAtMs,
                prepareMs - sqlMs, groupedMs - sqlMs, prepareMs - groupedMs, fingerprintHits, fingerprintMisses,
                countMs - prepareMs, watch.ElapsedMilliseconds - countMs,
                concurrency, restored, fetched, bytes, fetchMs, parseMs);
        return Enumerable.Range(0, projects.Length).ToDictionary(i => projects[i].Id, i => counts[i]);

        async ValueTask CountAsync(int index, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var project = projects[index];
            if (!snapshots.TryGetValue(project.Id, out var snapshot))
            {
                counts[index] = standalone.GetValueOrDefault(project.Id);
                return;
            }
            var familyId = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
            string? key = null;
            if (transaction is not null || string.IsNullOrWhiteSpace(snapshot.Sha256))
            {
                Interlocked.Increment(ref unstable);
                counts[index] = (await LoadAsync(ct)).Counts;
            }
            else
            {
                key = ProjectCountCheckpoint.Digest($"{scope}/{familyId}/{project.Id}/{snapshot.Id}/{snapshot.Sha256}/{fingerprints[familyId].Canonical}");
                keys[index] = key;
                var result = await ReferenceCounts.GetAsync(key, LoadAsync, ct);
                counts[index] = result.Counts;
                if (!result.Cacheable) Interlocked.Increment(ref unstable);
            }

            async Task<ReferenceCountResult> LoadAsync(CancellationToken token)
            {
                if (key is not null && saved is not null && saved.TryGet(key, out var cached))
                {
                    Interlocked.Increment(ref restored);
                    return new((cached.All, cached.Model, cached.Drawing));
                }

                // 一个大快照可超过 25 MB。逐个流转，不将同批所有 JSON 驻留于内存。
                if (transaction is null) await SnapshotReaders.WaitAsync(token);
                try
                {
                    var timer = Stopwatch.StartNew();
                    const string sql = """
                        SELECT id,sha256,CAST(CAST(root_json AS CHAR CHARACTER SET utf8mb4) AS BINARY) root_json
                        FROM reference_snapshot WHERE id=@Id AND project_id=@ProjectId
                        """;
                    var command = new CommandDefinition(sql, new { snapshot.Id, ProjectId = project.Id }, transaction, cancellationToken: token);
                    CountSnapshotRow? value;
                    if (transaction is not null) value = await connection.QuerySingleOrDefaultAsync<CountSnapshotRow>(command);
                    else
                    {
                        await using var read = new MySqlConnection(connectionString);
                        value = await read.QuerySingleOrDefaultAsync<CountSnapshotRow>(command);
                    }
                    Interlocked.Add(ref fetchMs, timer.ElapsedMilliseconds);
                    Interlocked.Increment(ref fetched);
                    token.ThrowIfCancellationRequested();
                    if (value is null) return new(standalone.GetValueOrDefault(project.Id), false);
                    timer.Restart();
                    Interlocked.Add(ref bytes, value.RootJson.Length);
                    var result = families[familyId].Index.CountSnapshot(value.RootJson, project.Id);
                    Interlocked.Add(ref parseMs, timer.ElapsedMilliseconds);
                    return new(result, value.Sha256 == snapshot.Sha256);
                }
                finally { if (transaction is null) SnapshotReaders.Release(); }
            }
        }
    }

    private sealed class CountSnapshotRow
    {
        public Guid ProjectId { get; init; }
        public Guid Id { get; init; }
        public string Sha256 { get; init; } = "";
        public byte[] RootJson { get; init; } = [];
    }

}
