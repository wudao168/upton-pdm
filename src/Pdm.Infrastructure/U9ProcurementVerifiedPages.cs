using System.IO.Compression;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class U9OpenApiClient
{
    // 查询身份包含完整筛选、投影和分页参数。已结束的批次只在同一轮中直接复用。
    private sealed class ProcurementPageQuery(string entity, string[] fields, object[] filters, string? stage,
        int batch, int batches, ProcurementReadSession session)
    {
        public string Entity => entity;
        public object[] Filters => filters;
        public string[] Fields => fields;
        public bool StandardOrders => entity == PurchaseOrderEntity && (fields == TrackingOrderFields || fields == CollectionOrderFields);
        public bool ProbeSharedOrders { get; set; } = true;
        public bool SharedPageMatched { get; set; }
        public bool MembershipChanged { get; set; }
        private int? observedTotal;
        public bool TotalChanged { get; private set; }
        public void ObserveTotal(int total)
        {
            observedTotal ??= total;
            if (total != observedTotal) TotalChanged = true;
        }
        public int Batch => batch;
        public int Batches => batches;
        public bool CanFilterIds => stage?.EndsWith(".Missing", StringComparison.Ordinal) != true;
        public string? BusinessDate { get; } = fields.FirstOrDefault(f => f.EndsWith(".BusinessDate", StringComparison.Ordinal));
        public bool Versioned => session.Versioned && fields.Length > 1 && !session.Unsupported.ContainsKey(entity);
        public string[] Details { get; } = [.. fields, "SysVersion", "ModifiedOn"];
        // 关联表字段和累计收货量可能独立变化，逐次读取实际值。
        public string[] Index { get; } = ["ID", "SysVersion", "ModifiedOn",
            .. fields.Where(f => f.Contains('.') || f is "Status" or "TotalRecievedQtyTU")];
        private (string Root, string[] Fields)[]? groups;

        // 同一单头只比较一次。两个投影返回的对象不完全相同时，仍逐字段按原规则核对。
        public bool MatchesStoredIndex(JsonElement row, JsonElement index)
        {
            if (!HasVersion(index)) return false;
            groups ??= Index.GroupBy(f => f.Split('.')[0]).Select(g => (g.Key, g.ToArray())).ToArray();
            foreach (var (root, members) in groups)
            {
                var hasRow = TryGetEntityProperty(row, root, out var before);
                var hasIndex = TryGetEntityProperty(index, root, out var after);
                if (!hasRow && !hasIndex) continue;
                if (hasRow && hasIndex && JsonMarshal.GetRawUtf8Value(before).SequenceEqual(JsonMarshal.GetRawUtf8Value(after))) continue;
                foreach (var member in members)
                    if (EntityText(row, member) != EntityText(index, member)) return false;
            }
            return true;
        }

        public bool ContainsIds(IEnumerable<string> ids) =>
            filters.OfType<ProcurementCondition>().FirstOrDefault(f => f.Field == "ID") is not { } existing ||
            ids.ToHashSet(StringComparer.Ordinal).IsSubsetOf(existing.Value.Split(','));

        public object[] RestrictToIds(string[] ids) =>
            [.. filters.Where(f => f is not ProcurementCondition { Field: "ID" }), ProcurementFilter("ID", ids)];

        public string Key { get; } = session.Cycle is null ? "" : Convert.ToHexString(SHA256.HashData(
            session.Cycle.Slot == 1
                ? JsonSerializer.SerializeToUtf8Bytes(new { session.Cycle.ScopeKey, entity, fields, filters, session.PageSize })
                : JsonSerializer.SerializeToUtf8Bytes(new { session.Cycle.ScopeKey, session.Cycle.Slot, entity, fields, filters, session.PageSize })));
    }

    private static bool HasVersion(JsonElement row) =>
        long.TryParse(EntityText(row, "SysVersion"), out var version) && version >= 0 &&
        !string.IsNullOrWhiteSpace(EntityText(row, "ModifiedOn"));

    private static bool MatchesIndex(JsonElement row, JsonElement index, string[] fields)
    {
        if (!HasVersion(index)) return false;
        foreach (var field in fields)
            if (EntityText(row, field) != EntityText(index, field)) return false;
        return true;
    }

    private static ProcurementCachedPage PackPage<T>(T rows)
    {
        using var output = new MemoryStream();
        using (var stream = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(stream, rows);
        var payload = output.ToArray();
        return new(payload, SHA256.HashData(payload));
    }

    private static T? UnpackPage<T>(ProcurementCachedPage? stored) where T : class
    {
        if (stored is null || !SHA256.HashData(stored.Payload).AsSpan().SequenceEqual(stored.Checksum)) return null;
        try
        {
            using var input = new MemoryStream(stored.Payload);
            using var stream = new BrotliStream(input, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<T>(stream);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private readonly record struct PageRead(JsonElement[] Rows, ProcurementStoredPage? Unchanged = null, string? SplitKey = null);

    private static Dictionary<string, JsonElement>? IndexStoredRows(JsonElement[]? rows, int pageSize)
    {
        if (rows is not { Length: > 0 } || rows.Length > pageSize) return null;
        var indexed = new Dictionary<string, JsonElement>(rows.Length, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var id = EntityText(row, "ID");
            if (string.IsNullOrWhiteSpace(id) || !indexed.TryAdd(id, row)) return null;
        }
        return indexed;
    }

    // 只有整页已结时才缩小投影。保留原筛选与行 ID 清单，避免丢失历史补录、撤销、改挂及无项目号的来源行。
    // 主数据描述等关联展示字段在到期复核时校对。混合页和断点沿用原投影，变动行补回原明细。
    private static string[]? CompletedIndex(ProcurementPageQuery query, JsonElement[] rows)
    {
        var kind = query.Entity switch
        {
            "UFIDA.U9.PR.PurchaseRequest.PRLine" => "PR",
            PurchaseOrderEntity => "PO",
            "UFIDA.U9.PM.Rcv.RcvLine" => "RCV",
            _ => null
        };
        if (kind is null || !query.CanFilterIds || !rows.All(Eligible)) return null;
        var quantities = kind switch
        {
            "PR" => new[] { "ReqQtyReqUOM", "ApprovedQtyReqUOM", "DeliveryDate" },
            "PO" => ["PurQtyTU", "NetMnyAC"],
            _ => ["RcvQtyTU", "ConfirmDate"]
        };
        return [.. query.Index.Where(f => f is not ("Project.ShortName" or "ItemInfo.ItemName" or
            "ItemInfo.ItemID.SPECS" or "ItemInfo.ItemID.DescFlexField.PubDescSeg3" or
            "PurchaseOrder.PurOper.Name" or "PurchaseOrder.PurAdviceMemo")), "SeiBanCode", .. quantities];

        bool Eligible(JsonElement row)
        {
            if (!HasVersion(row)) return false;
            var state = EntityText(row, "Status");
            if (kind == "RCV") return (state is "5" or "业务关闭") && !Canceled(row, "Receivement")
                && ParseDecimalValue(EntityText(row, "RcvQtyTU")) > 0;
            if (state is not ("3" or "自然关闭")) return false;
            if (kind == "PR") return !Canceled(row, "PR");
            var quantity = ParseDecimalValue(EntityText(row, "PurQtyTU"));
            return !Canceled(row, "PurchaseOrder") && quantity > 0 && quantity == ParseDecimalValue(EntityText(row, "TotalRecievedQtyTU"));
        }
    }

    private async Task<PageRead> ReadVerifiedPageAsync(string baseUrl, ProcurementReadSession session,
        ProcurementPageQuery query, int page, ProcurementStoredPage? cached, U9ProcurementTimings.Measurement? timing, CancellationToken ct)
    {
        var cycle = session.Cycle;
        var oldRows = UnpackPage<JsonElement[]>(cached);
        var previous = IndexStoredRows(oldRows, session.PageSize);
        var reused = 0;
        var unchangedCachedPage = false;
        var fallback = cached is not null && previous is null;
        JsonElement[] rows;
        try
        {
            if (oldRows is not null && previous is not null && query.Versioned)
            {
                using var verify = cycle?.Resuming == true ? U9SyncTrace.Stage("核对旧备料断点") : null;
                var compact = cycle is { ReuseIssuedAsync: not null, Resuming: false, ReviewCompleted: false }
                    ? CompletedIndex(query, oldRows) : null;
                var probe = compact ?? query.Index;
                var action = cycle?.Resuming == true ? "核对旧断点" : compact is null ? "核对版本" : "核对已结单据变动";
                var index = await FetchPageAsync(baseUrl, session, query, probe, query.Filters, page, action, timing, ct, true);
                if (compact is not null) U9SyncTrace.Count("已结单据精简核对", index.Length, 1);
                var changed = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                var sameOrder = index.Length == oldRows.Length;
                for (var i = 0; i < index.Length; i++)
                {
                    var item = index[i];
                    var id = EntityText(item, "ID")!;
                    sameOrder = sameOrder && EntityText(oldRows[i], "ID") == id;
                    if (!previous.TryGetValue(id, out var old) || !(compact is null
                        ? query.MatchesStoredIndex(old, item) : MatchesIndex(old, item, compact)))
                        changed.Add(id, item);
                }
                // 重新排序时按当前清单重新落盘，防止下次直接续读又回到旧顺序。
                if (index.Length != oldRows.Length || changed.Keys.Any(id => !previous.ContainsKey(id)))
                    query.MembershipChanged = true;
                unchangedCachedPage = changed.Count == 0 && sameOrder;
                if (compact is null && index.Length >= oldRows.Length && query.StandardOrders && session.PurchaseOrders is { } reader)
                {
                    var sharedRows = 0;
                    foreach (var (id, item) in changed)
                    {
                        if (!TrySharedOrder(reader, query, id, item, out var shared)) continue;
                        previous[id] = shared;
                        changed.Remove(id);
                        sharedRows++;
                    }
                    RecordSharedOrders(sharedRows);
                }
                if (unchangedCachedPage)
                {
                    rows = oldRows;
                    reused = rows.Length;
                }
                // 变短的页（含突然变空）需再用原明细投影确认，防止不完整的清单被当成删除。
                else if (index.Length < oldRows.Length || changed.Count > 0 && (changed.Count == index.Length ||
                    changed.Values.Any(item => !HasVersion(item)) || changed.Keys.Any(id => id.Contains(','))))
                {
                    // 无版本、整页变化或无法安全限定行号时按原条件复读本页。
                    fallback = true;
                    rows = await ReadOrderDetailPageAsync(baseUrl, session, query, query.Details, query.Filters, page,
                        "重读整页", timing, ct, true);
                    if (!rows.Select(x => EntityText(x, "ID")).ToHashSet().SetEquals(index.Select(x => EntityText(x, "ID"))))
                        throw IncompleteVerification("U9C采购分页范围在核对时发生变化，已保留上次采购快照。");
                }
                else
                {
                    foreach (var batch in ProcurementChanges(changed, cycle, query))
                    {
                        var ids = batch.Ids;
                        var pending = ids.ToHashSet(StringComparer.Ordinal);
                        if (!query.ContainsIds(ids)) throw IncompleteVerification("U9C采购变更行超出原关联范围。");
                        var filters = query.RestrictToIds(ids);
                        var details = await ReadProcurementChangesAsync(baseUrl, session, query, batch, filters, changed, probe, timing, ct);
                        foreach (var row in details)
                        {
                            var id = EntityText(row, "ID")!;
                            if (!pending.Remove(id) || !MatchesIndex(row, changed[id], probe))
                                throw IncompleteVerification("U9C采购变更行的版本或范围已变化，已保留上次采购快照。");
                            previous[id] = row;
                        }
                        if (pending.Count > 0)
                            throw IncompleteVerification("U9C采购变更行读取不完整，已保留上次采购快照。");
                    }
                    // 仅保留本轮仍存在且在范围内的 ID，删除、撤销、改挂项目和分页移动均由本轮驱动。
                    rows = index.Select(item => previous[EntityText(item, "ID")!]).ToArray();
                    reused = rows.Length - changed.Count;
                }
            }
            else
            {
                var sharedPage = await TryReadSharedOrderPageAsync(baseUrl, session, query, page, timing, ct);
                if (sharedPage is not null)
                {
                    rows = sharedPage;
                    reused = rows.Length;
                }
                else
                {
                    var useIndex = query.Versioned;
                    rows = await ReadOrderDetailPageAsync(baseUrl, session, query, useIndex ? query.Details : query.Fields,
                        query.Filters, page, "读取明细", timing, ct, useIndex);
                }
            }
        }
        catch (UnsupportedVersionFieldsException)
        {
            session.Unsupported.TryAdd(query.Entity, true);
            fallback = true;
            rows = await FetchPageAsync(baseUrl, session, query, query.Fields, query.Filters, page,
                "按原字段读取", timing, ct, false);
        }
        if (query.Versioned && rows.Length > 0 && !rows.All(row => HasVersion(row))) fallback = true;
        if (query.Fields.Length > 1)
            session.Timings?.VerifiedPage(reused, rows.Length - reused, fallback);
        if (cycle?.Resuming == true && cached is not null && reused > 0)
            U9SyncTrace.Count("核对后复用旧备料明细", reused, 1);
        return new(rows, unchangedCachedPage ? cached : null);

        PdmRuleException IncompleteVerification(string reason) => session.CanDefer(ct) && cycle?.Resuming == true
            ? new ProcurementPageUnavailableException(reason) : new PdmRuleException(reason);
    }

    private sealed record ProcurementChangeBatch(string[] Ids, string? DateValues);

    private IEnumerable<ProcurementChangeBatch> ProcurementChanges(Dictionary<string, JsonElement> changes,
        ProcurementReadCycle? cycle, ProcurementPageQuery query)
    {
        var batchSize = Math.Clamp((procurementTuning ?? new()).ScopeBatchSize, 1, 500);
        if (query.BusinessDate is not { } dateField || cycle?.DocumentFrom is not { } from || cycle.DocumentThrough is not { } through)
        {
            foreach (var ids in changes.Keys.Chunk(batchSize)) yield return new(ids, null);
            yield break;
        }
        // U9C CommonEntity 的日期筛选只使用已经在测试账套核对过的 IN。零点以外的日期和历史修正按 ID 读取。
        var dated = new SortedDictionary<int, List<(string Id, DateOnly Day)>>();
        var daysPerRequest = U9SyncTrace.ActivePolicy?.DatesPerRequest ?? 31;
        var open = new List<string>();
        var other = new List<string>();
        foreach (var entry in changes)
        {
            var date = EntityDate(entry.Value, dateField);
            if (date is null || date.Value.TimeOfDay != TimeSpan.Zero)
            {
                other.Add(entry.Key);
                continue;
            }
            var day = DateOnly.FromDateTime(date.Value.Date);
            if (day < from || day > through)
            {
                var kind = query.Entity.EndsWith(".PRLine", StringComparison.Ordinal) ? "PR" :
                    query.Entity.EndsWith(".POLine", StringComparison.Ordinal) ? "PO" : "";
                if (cycle.PrioritizeOpenDocuments && kind.Length > 0 &&
                    ProcurementStatus(kind, EntityText(entry.Value, "Status")) is >= 0 and <= 2 &&
                    !Canceled(entry.Value, kind == "PR" ? "PR" : "PurchaseOrder"))
                    open.Add(entry.Key);
                else other.Add(entry.Key);
                continue;
            }
            var window = (day.DayNumber - from.DayNumber) / daysPerRequest;
            if (!dated.TryGetValue(window, out var bucket)) dated.Add(window, bucket = []);
            bucket.Add((entry.Key, day));
        }
        foreach (var ids in open.Chunk(batchSize)) yield return new(ids, null);
        foreach (var bucket in dated.Values)
            foreach (var group in bucket.Chunk(batchSize))
                yield return new(group.Select(x => x.Id).ToArray(),
                    string.Join(',', group.Select(x => x.Day).Distinct().Order()
                        .Select(day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 00:00:00")));
        foreach (var ids in other.Chunk(batchSize)) yield return new(ids, null);
    }

    private async Task<JsonElement[]> ReadProcurementChangesAsync(string baseUrl, ProcurementReadSession session,
        ProcurementPageQuery query, ProcurementChangeBatch batch, object[] filters, Dictionary<string, JsonElement> index, string[] probe,
        U9ProcurementTimings.Measurement? timing, CancellationToken ct)
    {
        if (batch.DateValues is { } dates && query.BusinessDate is { } field &&
            !session.UnsupportedDates.ContainsKey(query.Entity))
        {
            using var stage = U9SyncTrace.Stage("按单据日期补读");
            try
            {
                var result = await ReadOrderDetailPageAsync(baseUrl, session, query, query.Details,
                    [.. filters, new { Field = field, Operator = "in", Value = dates }], 1, "按单据日期补读", timing, ct, true);
                U9SyncTrace.Count("按单据日期补读", result.Length, 1);
                if (result.Length == batch.Ids.Length && result.Select(row => EntityText(row, "ID")!).ToHashSet()
                    .SetEquals(batch.Ids) && result.All(row => MatchesIndex(row, index[EntityText(row, "ID")!], probe)))
                    return result;
            }
            catch (PdmRuleException) when (!ct.IsCancellationRequested)
            {
                // 日期条件不兼容或返回范围变更时，使用同批 ID 重读。原始清单的版本和完整性校验仍然生效。
            }
            session.UnsupportedDates.TryAdd(query.Entity, true);
        }
        using var correction = U9SyncTrace.Stage("按行号核对变更及历史修正");
        var details = await ReadOrderDetailPageAsync(baseUrl, session, query, query.Details,
            filters, 1, "补读变更", timing, ct, true);
        U9SyncTrace.Count("按行号核对变更及历史修正", details.Length, 1);
        return details;
    }

    private sealed class UnsupportedVersionFieldsException : Exception;

    private async Task<JsonElement[]> FetchPageAsync(string baseUrl, ProcurementReadSession session,
        ProcurementPageQuery query, string[] fields, object[] filters, int page, string operation,
        U9ProcurementTimings.Measurement? timing, CancellationToken ct, bool versioned, SplitRequest? split = null)
    {
        var size = split?.Size ?? session.PageSize;
        timing?.BeginPage(split?.OriginalPage ?? page, query.Batch, query.Batches, operation);
        var payload = JsonSerializer.Serialize(new { EntityFullName = query.Entity, ReturnFields = fields,
            PageIndex = page, PageSize = size, Filters = filters });
        var renew = session.Renew;
        while (true)
        {
            var current = session.Current;
            var defer = session.Cycle?.DeferUnavailableBatches == true;
            using var response = await ReadCommonEntityPageAsync(baseUrl, current.Token, payload, ct, timing, split?.OriginalPage ?? page, defer);
            if (defer && response.Headers.RetryAfter is null && ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout))
                throw new ProcurementPageUnavailableException($"U9C采购实体查询失败：HTTP {(int)response.StatusCode}。", (int)response.StatusCode);
            if (!response.IsSuccessStatusCode) throw new PdmRuleException($"U9C采购实体查询失败：HTTP {(int)response.StatusCode}。");
            using var document = ParseJson(await response.Content.ReadAsStringAsync(ct), "U9C采购实体查询响应不是有效JSON。");
            var root = document.RootElement;
            var code = ReadInt(root, "ResCode");
            if (code == 402 && renew is not null)
            {
                ct.ThrowIfCancellationRequested();
                await session.RenewOnceAsync(current, timing, ct);
                renew = null;
                continue;
            }
            if (code == 402 && session.Renew is not null)
                throw new PdmRuleException($"U9C令牌续期后仍然过期（{query.Entity}，第{page}页，ResCode={code}），本次未更新采购快照。");
            if (code != 0 || ReadBool(root, "Success") == false)
            {
                var message = ReadMessage(root);
                if (versioned && (message?.Contains("SysVersion", StringComparison.OrdinalIgnoreCase) == true ||
                    message?.Contains("ModifiedOn", StringComparison.OrdinalIgnoreCase) == true))
                    throw new UnsupportedVersionFieldsException();
                if (defer && code >= 500) throw new ProcurementPageUnavailableException($"U9C采购实体查询失败（{query.Entity}, ResCode={code}）：{message}。", code);
                throw new PdmRuleException($"U9C采购实体查询失败（{query.Entity}, ResCode={code}）：{message}。");
            }
            if (!TryGet(root, "Data", out var data) || data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                || data.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(data.GetString()))
                throw PageValidationFailure("U9C采购实体查询未返回明细集合，无法确认是否为空。");
            // 直接复制数组元素一次。兼容接口将 Data 序列化为字符串的旧形式。
            var rows = data.ValueKind == JsonValueKind.Array
                ? data.EnumerateArray().Select(item => item.Clone()).ToArray()
                : ReadDataRows(root).ToArray();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in rows)
            {
                var id = EntityText(item, "ID");
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                    throw PageValidationFailure($"U9C采购实体分页返回空或重复ID：{query.Entity}；保留上一份快照。");
            }
            var count = ReadInt(root, "TotalCount");
            // 只比较同一查询的页，不能把按 ID 补读的子集数量当作整批总数。
            if (session.Cycle is { Resuming: true } && ReferenceEquals(filters, query.Filters) && count is > 0)
                query.ObserveTotal(count.Value);
            if ((session.Cycle is not null || query.StandardOrders && versioned) && (rows.Length > size || count is > 0 and var total &&
                rows.Length != Math.Clamp(total - (long)(page - 1) * size, 0, size)))
                throw PageValidationFailure("U9C采购明细与返回总数不符，已保留上次采购快照。");
            if (split is not null)
            {
                split.Total = count;
                session.ReportActivity();
                return rows;
            }
            timing?.Page(rows.Length);
            session.CompletePage();
            return rows;

            PdmRuleException PageValidationFailure(string detail) => defer ? new ProcurementPageUnavailableException(detail) : new PdmRuleException(detail);
        }
    }
}
