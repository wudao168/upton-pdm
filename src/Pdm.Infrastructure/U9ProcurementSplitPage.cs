using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class U9OpenApiClient
{
    private sealed class SplitRequest(int originalPage, int size)
    {
        public int OriginalPage => originalPage;
        public int Size => size;
        public int? Total { get; set; }
    }

    private static readonly string[] SplitIdentity = ["ID", "SysVersion", "ModifiedOn"];
    private sealed record SplitCheckpoint(string[] Order, int? Total, JsonElement[] Rows);

    // 不改变主查询的分页。只在原页失败后取同筛选、同页码的行清单，子请求在原条件上收窄 ID。
    private async Task<PageRead> ReadRecoverablePageAsync(
        string baseUrl, ProcurementReadSession session, ProcurementPageQuery query, int page,
        U9ProcurementTimings.Measurement? timing, CancellationToken ct)
    {
        var limit = Math.Clamp(procurementTuning?.SplitRequestLimit ?? 64, 0, 256);
        if (session.Cycle is not { DeferUnavailableBatches: true } cycle || query.Fields.Length <= 1 ||
            !query.Versioned || session.PageSize <= 1 || limit < 3)
            return await ReadVerifiedPageAsync(baseUrl, session, query, page, timing, ct);

        // 独立查询键避免半页被其他读取、增量核对或旧版本视为完整页。只对正常断点未命中的页查询。
        string PartialKey() => Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"split-v1/{query.Key}/{page}")));
        string? key = null;
        SplitCheckpoint? saved = null;
        if (cycle.Resuming && cycle.CheckpointsEnabled)
        {
            key = PartialKey();
            saved = UnpackPage<SplitCheckpoint>(await cycle.Store.FindCheckpointPageAsync(cycle, key, 1, ct));
        }
        if (saved is null)
        {
            try { return await ReadVerifiedPageAsync(baseUrl, session, query, page, timing, ct); }
            catch (ProcurementPageUnavailableException error) when (
                error.SourceCode == 500 && query.Versioned && !ct.IsCancellationRequested)
            {
                // 仅拆分明确返回 500 的明细页，认证、限流、取消和普通超时沿用原处理。
            }
        }
        key ??= PartialKey();
        session.TrackQuery(key);
        timing?.BeginSplit();
        var recovery = new SplitPageRecovery(page, query, timing);
        try
        {
            var rows = await RecoverSplitPageAsync(baseUrl, session, cycle, recovery, key, saved, limit, ct);
            timing?.RecoveredPage();
            timing?.Page(rows.Length);
            session.Timings?.VerifiedPage(recovery.Reused, rows.Length - recovery.Reused, false);
            session.CompletePage();
            return new(rows, SplitKey: recovery.Stored ? key : null);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is ProcurementPageUnavailableException or UnsupportedVersionFieldsException)
        {
            var reason = recovery.Reason ?? (error is UnsupportedVersionFieldsException
                ? "接口未提供行版本，无法确认拆分范围"
                : error is ProcurementPageUnavailableException { SourceCode: 500 }
                    ? "U9C 行清单查询返回 500，无法确认原页范围"
                    : "行清单或分组明细不完整，无法核实缺口");
            timing?.RecordGap(query.Batch, page, reason, recovery.Pending, recovery.Skipped);
            throw new ProcurementPageUnavailableException(reason, (error as ProcurementPageUnavailableException)?.SourceCode,
                recovery.KnownPage && recovery.Skipped.Count > 0);
        }
    }

    private sealed class SplitPageRecovery(int page, ProcurementPageQuery query, U9ProcurementTimings.Measurement? timing)
    {
        public int Page => page;
        public ProcurementPageQuery Query => query;
        public U9ProcurementTimings.Measurement? Timing => timing;
        public int Reused { get; set; }
        public bool Stored { get; set; }
        public bool KnownPage { get; set; }
        public int? Pending { get; set; }
        public string? Reason { get; set; }
        public List<int> Skipped { get; } = [];
        public ProcurementPageUnavailableException Gap(string reason, int? code = null)
        {
            Reason = reason;
            return new(reason, code);
        }
    }

    private async Task<JsonElement[]> RecoverSplitPageAsync(string baseUrl, ProcurementReadSession session,
        ProcurementReadCycle cycle, SplitPageRecovery recovery, string key, SplitCheckpoint? saved, int limit, CancellationToken ct)
    {
        var query = recovery.Query;
        var page = recovery.Page;
        var timing = recovery.Timing;
        var calls = 0;
        var maxSize = Math.Clamp(procurementTuning?.ScopeBatchSize ?? 500, 1, 500);
        var sizes = (procurementTuning?.SplitBatchSizes ?? [500, 100, 10, 1]).Append(1)
            .Where(n => n > 0).Select(n => Math.Min(n, maxSize)).Where(n => n < session.PageSize)
            .Distinct().OrderDescending().ToArray();
        var indexSize = session.PageSize;
        async Task<(JsonElement[] Rows, int? Total)> Fetch(string[]? ids, string[]? indexFields = null, int indexPage = 1)
        {
            ct.ThrowIfCancellationRequested();
            var split = new SplitRequest(page, ids?.Length ?? indexSize);
            var filters = query.Filters;
            if (ids is not null)
            {
                // 关联补查已经有限定 ID 的条件。只能用通过原条件验证的子集替换该条件。
                filters = [.. filters.Where(f => f is not ProcurementCondition { Field: "ID" }), ProcurementFilter("ID", ids)];
            }
            if (calls >= limit) throw recovery.Gap("已达到单页拆分请求上限，剩余明细待补读");
            calls++;
            timing?.SplitRequest();
            var rows = await FetchPageAsync(baseUrl, session, query, indexFields ?? query.Details,
                filters, indexPage, ids is null ? "核对失败页行清单" : $"拆分补读 {ids.Length} 行",
                timing, ct, true, split);
            return (rows, split.Total);
        }

        // 原页的行清单也返回 500 时，按相同偏移拆成能整除原页的窗口。每段必须有一致的总数。
        async Task<(JsonElement[] Rows, int? Total)> ReadIndex(string[] fields)
        {
            if (indexSize == session.PageSize)
            {
                try { return await Fetch(null, fields, page); }
                catch (ProcurementPageUnavailableException error) when (error.SourceCode == 500 && !ct.IsCancellationRequested)
                {
                    var smaller = sizes.FirstOrDefault(n => session.PageSize % n == 0 && 2 * (session.PageSize / n) + 2 <= limit);
                    if (smaller == 0) throw;
                    indexSize = smaller;
                }
            }
            var parts = session.PageSize / indexSize;
            var members = new List<JsonElement>();
            int? count = null;
            for (var part = 1; part <= parts; part++)
            {
                var (rows, total) = await Fetch(null, fields, checked((page - 1) * parts + part));
                if (total is not > 0 || count.HasValue && total != count)
                    throw recovery.Gap("拆分行清单的总数缺失或不一致");
                count = total;
                members.AddRange(rows);
                if (rows.Length < indexSize) break;
            }
            if (members.Select(row => EntityText(row, "ID")).Distinct().Count() != members.Count)
                throw recovery.Gap("拆分行清单有重复行号");
            return (members.ToArray(), count);
        }

        using var stage = U9SyncTrace.Stage("拆分失败页");
        // 已存部分明细时沿用增量核对的关联字段，单头状态可能独立于明细行版本变化。
        var identity = saved is null ? SplitIdentity : query.Index;
        var (index, total) = await ReadIndex(identity);
        if (index.Length == 0 || (index.Length < session.PageSize && total is not > 0) ||
            index.Any(row => !HasVersion(row) || EntityText(row, "ID")!.Contains(',')))
            throw recovery.Gap("未取得完整且有版本的行清单");
        recovery.KnownPage = total > 0;
        var order = index.Select(row => EntityText(row, "ID")!).ToArray();
        var expected = index.ToDictionary(row => EntityText(row, "ID")!, StringComparer.Ordinal);
        if (query.Filters.OfType<ProcurementCondition>().FirstOrDefault(f => f.Field == "ID") is { } existing &&
            !expected.Keys.ToHashSet(StringComparer.Ordinal).IsSubsetOf(existing.Value.Split(',')))
            throw recovery.Gap("行清单超出原关联范围");
        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        bool Matches(JsonElement row) => expected.TryGetValue(EntityText(row, "ID") ?? "", out var item) &&
            MatchesIndex(row, item, identity);
        if (saved is not null)
        {
            if (saved.Total != total || !saved.Order.SequenceEqual(order))
            {
                // 页界变化时不能与相邻旧页混拼。只重置这一路的这个筛选批次，不动其他阶段。
                await cycle.Store.ResetCheckpointAsync(cycle, query.Key, ct);
                await cycle.Store.ResetCheckpointAsync(cycle, key, ct);
                throw recovery.Gap("原页范围已变化，下次重新读取该查询批次");
            }
            recovery.Stored = true;
            foreach (var row in saved.Rows)
                if (Matches(row)) found[EntityText(row, "ID")!] = row;
            recovery.Reused = found.Count;
            timing?.ReuseSplitRows(found.Count);
        }
        var remaining = order.Where(id => !found.ContainsKey(id)).ToArray();
        var written = found.Count;
        List<string[]> groups = [remaining];
        var exhausted = false;
        // 先遍历同一级所有分组，下一层只处理仍失败的 ID。为最终行清单复核预留查询。
        foreach (var size in sizes)
        {
            // 末尾短分组不重复查询，直接留到更小的层级。
            var failed = groups.Where(ids => ids != remaining && ids.Length <= size).ToList();
            foreach (var group in groups.Where(ids => ids == remaining || ids.Length > size).SelectMany(ids => ids.Chunk(size)))
            {
                if (calls >= limit - session.PageSize / indexSize) { exhausted = true; break; }
                try
                {
                    var (rows, groupTotal) = await Fetch(group);
                    if (rows.Length != group.Length || groupTotal is > 0 && groupTotal != group.Length ||
                        !group.ToHashSet(StringComparer.Ordinal).SetEquals(rows.Select(r => EntityText(r, "ID")!)) ||
                        !rows.All(Matches))
                        throw recovery.Gap("分组行号、数量或版本与原页不符");
                    foreach (var row in rows) found.Add(EntityText(row, "ID")!, row);
                }
                catch (ProcurementPageUnavailableException error) when (error.SourceCode == 500 && !ct.IsCancellationRequested)
                {
                    if (group.Length > 1) failed.Add(group);
                    else recovery.Skipped.Add(Array.IndexOf(order, group[0]) + 1);
                }
            }
            if (cycle.CheckpointsEnabled && found.Count > written && found.Count < order.Length)
            {
                await cycle.Store.SavePageAsync(cycle, key, 1, PackPage(new SplitCheckpoint(order, total, found.Values.ToArray())), ct);
                recovery.Stored = true;
                written = found.Count;
            }
            if (failed.Count == 0 || exhausted) break;
            groups = failed;
        }
        if (found.Count != order.Length)
        {
            recovery.Pending = order.Length - found.Count;
            throw recovery.Gap(exhausted ? "已达到单页拆分请求上限，剩余明细待补读" : "U9C 单行查询返回 500，已跳过并保留缺口", 500);
        }
        var (verified, verifiedTotal) = await ReadIndex(SplitIdentity);
        if (verifiedTotal != total || !order.SequenceEqual(verified.Select(r => EntityText(r, "ID"))) ||
            !verified.All(row => MatchesIndex(row, expected[EntityText(row, "ID")!], SplitIdentity)))
            throw recovery.Gap("补读期间原页行序、数量或版本发生变化");

        ct.ThrowIfCancellationRequested();
        U9SyncTrace.Count("拆分失败页", found.Count, calls);
        return order.Select(id => found[id]).ToArray();
    }
}
