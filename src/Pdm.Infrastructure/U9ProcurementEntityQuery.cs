using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class U9OpenApiClient
{
    private const int ProcurementShipmentBatchSize = 100;
    private const string PurchaseReceiptType = "RCV01";
    private const string PurchaseOrderEntity = "UFIDA.U9.PM.PO.POLine";
    private sealed class ProcurementPageUnavailableException(string message, int? sourceCode = null, bool knownGap = false) : PdmRuleException(message)
    {
        public int? SourceCode { get; } = sourceCode;
        public bool KnownGap { get; } = knownGap;
    }
    private static readonly string[] TrackingOrderFields = ["ID", "DocLineNo", "PurchaseOrder.Org.Code", "PurchaseOrder.DocNo",
        "PurchaseOrder.BusinessDate", "CreatedOn", "Project.Code", "Project.ShortName", "SeiBanCode", "ItemInfo.ItemCode",
        "ItemInfo.ItemName", "PurQtyTU", "PurchaseOrder.Cancel.Canceled", "NetMnyAC", "Status", "Cancel.Canceled",
        "TotalRecievedQtyTU", "PurchaseOrder.PurOper.Name", "PurchaseOrder.PurAdviceMemo", "PurchaseOrder.DocumentType.ShortName",
        "SrcDocInfo.SrcDocLine.EntityID", "ItemInfo.ItemID.SPECS", "ItemInfo.ItemID.DescFlexField.PubDescSeg3"];
    private static readonly TimeSpan[] ProcurementPageRetryDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1)];

    private sealed record ProcurementEntity(string Entity, string Kind, string Header, string Subproject,
        string Item, string Quantity, string? Date = null, string? Unit = null);

    private static readonly ProcurementEntity[] ProcurementEntities = [
        new("UFIDA.U9.PR.PurchaseRequest.PRLine", "PR", "PR", "SeiBanCode", "ItemInfo.ItemCode", "ReqQtyReqUOM"),
        new(PurchaseOrderEntity, "PO", "PurchaseOrder", "SeiBanCode", "ItemInfo.ItemCode", "PurQtyTU"),
        new("UFIDA.U9.PM.Rcv.RcvLine", "RCV", "Receivement", "SeiBanCode", "ItemInfo.ItemCode", "RcvQtyTU", "ConfirmDate", "TradeUOM.Name"),
        new("UFIDA.U9.IssueNew.MaterialDeliveryDocBE.MaterialDeliveryDocLine", "ISSUE", "MaterialDeliveryDoc", "SeibanCode", "ItemInfo.Code", "IssuedQtyUOM", "MaterialDeliveryDoc.ConfirmDate", "IssueUOM.Name"),
        new("UFIDA.U9.InvDoc.MiscShip.MiscShipmentL", "MISC", "MiscShip", "SeibanCode", "ItemInfo.ItemCode", "StoreUOMQty", "MiscShip.BusinessDate", "StoreUOM.Name"),
        new("UFIDA.U9.InvDoc.TransferForm.TransferFormSL", "TRANSFER", "TransferFormL.TransferForm", "SeibanCode", "ItemInfo.ItemCode", "StoreUOMQty", "TransferFormL.TransferForm.BusinessDate", "StoreUOM.Name")
    ];

    private async Task<U9ProcurementQueryResult> QueryProcurementEntitiesAsync(string baseUrl, ProcurementReadSession session,
        string organization, IReadOnlyCollection<string> projectCodes, CancellationToken cancellationToken,
        ProcurementListScope? listScope = null)
    {
        var codes = projectCodes.Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (codes.Length == 0) return new(0, true, null, []);
        var projectSet = codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        organization = Required(organization, "组织编码");
        var output = new List<U9ProcurementSourceRow>();
        var prIds = new HashSet<string>(StringComparer.Ordinal);
        var orders = new Dictionary<string, U9ProcurementSourceRow>();
        var selected = listScope?.MaterialCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        object[] MaterialFilters(string field) => listScope is null ? [] : [ProcurementFilter(field, listScope.MaterialCodes.ToArray())];
        var applyFields = new[] { "ID", "IssueApplyDoc.ID", "IssueApplyDoc.Org.Code", "ItemInfo.ID", "Project.Code", "Project.ShortName", "IssueOrgSeibanNo" };
        var applications = (await QueryProcurementScopedEntitiesAsync(baseUrl, session,
            "UFIDA.U9.IssueNew.IssueApplyBE.IssueApplyDocLine", applyFields, codes, "IssueOrgSeibanNo", null, [], MaterialFilters("ItemInfo.Code"), "Apply", cancellationToken))
            .Where(row => EntityText(row, "IssueApplyDoc.Org.Code") == organization)
            .Where(row => listScope is null || listScope.ContainsProject(EntityText(row, "Project.Code"), EntityText(row, "IssueOrgSeibanNo"), movement: true))
            .ToDictionary(row => EntityText(row, "ID")!);
        foreach (var spec in ProcurementEntities)
        {
            session.BeginEntity();
            var h = spec.Header;
            var fields = new List<string> { "ID", "DocLineNo", h + ".Org.Code", h + ".DocNo", h + ".BusinessDate",
                spec.Kind is "ISSUE" or "MISC" ? h + ".CreatedOn" : "CreatedOn",
                "Project.Code", "Project.ShortName", spec.Subproject, spec.Item, spec.Item.Replace("Code", "Name"), spec.Quantity, h + ".Cancel.Canceled" };
            if (spec.Date is not null) fields.Add(spec.Date);
            if (spec.Unit is not null) fields.Add(spec.Unit);
            var extra = spec.Kind switch {
                "PR" => new[] { "Status", "Cancel.Canceled", "ApprovedQtyReqUOM", "DeliveryDate", "ItemInfo.ItemID.SPECS", "ItemInfo.ItemID.DescFlexField.PubDescSeg3" },
                "PO" => [],
                "RCV" => new[] { "Status", "Cancel.Canceled", "Receivement.RcvDocType.Code", "SrcPO.SrcDocLine.EntityID", "SrcPO.SrcDocLine.EntityType" },
                "ISSUE" => new[] { "MaterialDeliveryDoc.DocState", "MaterialDeliveryDoc.IssueType", "ItemInfo.ID", "SourceDoc.SrcDocLine.EntityID", "SourceDoc.SrcDocLine.EntityType", "SourceDoc.SrcDoc.EntityID" },
                "MISC" => new[] { "MiscShip.Status" },
                _ => new[] { "Project.ID", "TransferFormL.TransferForm.Status", "TransferFormType", "TransferFormL.TransferFormType", "TransferFormL.Project.ID", "TransferFormL.SeibanCode" }
            };
            fields.AddRange(extra);
            var linkedField = spec.Kind == "PO" ? "SrcDocInfo.SrcDocLine.EntityID" : spec.Kind == "ISSUE" ? "SourceDoc.SrcDocLine.EntityID" : null;
            var linkedIds = spec.Kind == "PO" ? prIds.ToArray() : spec.Kind == "ISSUE" ? applications.Keys.ToArray() : [];
            // 采购入库在两路查询中都先限定组织和单据类型，返回后仍按原规则核验。
            // 状态可能是编码或中文，保留本地判定，不能依赖采购来源行筛选入库单。
            object[] fixedFilters = spec.Kind == "RCV"
                ? [ProcurementFilter(h + ".Org.Code", organization), ProcurementFilter(h + ".RcvDocType.Code", PurchaseReceiptType)]
                : [];
            if (listScope is not null) fixedFilters = [.. fixedFilters, .. MaterialFilters(spec.Item)];
            var projection = spec.Kind == "PO" ? TrackingOrderFields : fields.Distinct().ToArray();
            var rows = await QueryProcurementScopedEntitiesAsync(baseUrl, session, spec.Entity, projection,
                codes, spec.Subproject, linkedField, linkedIds, fixedFilters, spec.Kind, cancellationToken);
            try
            {
                using var mapping = session.Timings?.Measure("Map");
                MapRows();
            }
            catch (PdmRuleException error) when (session.CanDefer(cancellationToken))
            {
                await session.ResetEntityAsync(cancellationToken);
                session.DeferBatch();
                logger?.LogWarning(error, "U9C 采购阶段 {Entity} 的明细校验未通过，该阶段待补读，其他阶段继续。", spec.Entity);
            }

            void MapRows()
            {
                foreach (var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (EntityText(row, h + ".Org.Code") != organization) continue;
                    var kind = spec.Kind;
                    var canceled = Canceled(row, h);
                    var statusField = kind == "ISSUE" ? h + ".DocState" : kind is "MISC" or "TRANSFER" ? h + ".Status" : "Status";
                    var statusText = EntityText(row, statusField);
                    var status = ProcurementStatus(kind, statusText);
                    if (kind == "PO" && EntityText(row, h + ".DocumentType.ShortName") != "PO01") continue;
                    if (kind == "RCV" && (canceled || EntityText(row, h + ".RcvDocType.Code") != PurchaseReceiptType || status is not (4 or 5))) continue;
                    if (kind == "ISSUE" && (canceled || status is not (2 or 3) || EntityText(row, h + ".IssueType") is not ("材料出库" or "0"))) continue;
                    if (kind is "MISC" or "TRANSFER" && (canceled || status != 2)) continue;
                    if (kind == "TRANSFER" && (EntityText(row, "TransferFormType") is not ("转换后" or "1")
                        || EntityText(row, "TransferFormL.TransferFormType") is not ("转换前" or "0")
                        || (EntityText(row, "Project.ID") == EntityText(row, "TransferFormL.Project.ID")
                            && (EntityText(row, spec.Subproject) ?? "") == (EntityText(row, "TransferFormL.SeibanCode") ?? "")))) continue;
                    var projectCode = EntityText(row, "Project.Code");
                    var projectName = EntityText(row, "Project.ShortName");
                    var subproject = EntityText(row, spec.Subproject);
                    if (kind == "ISSUE" && EntityText(row, "SourceDoc.SrcDocLine.EntityType") == "UFIDA.U9.IssueNew.IssueApplyBE.IssueApplyDocLine"
                        && applications.TryGetValue(EntityText(row, "SourceDoc.SrcDocLine.EntityID") ?? "", out var application)
                        && EntityText(application, "ItemInfo.ID") == EntityText(row, "ItemInfo.ID")
                        && EntityText(application, "IssueApplyDoc.ID") == EntityText(row, "SourceDoc.SrcDoc.EntityID"))
                    {
                        projectCode = EntityText(application, "Project.Code"); projectName = EntityText(application, "Project.ShortName");
                        subproject = EntityText(application, "IssueOrgSeibanNo");
                        if (string.IsNullOrEmpty(EntityText(row, "Project.Code")) && string.IsNullOrEmpty(EntityText(row, spec.Subproject))) kind = "DIRECT";
                    }
                    if (spec.Kind == "ISSUE" && !projectSet.Contains(projectCode ?? "") && !projectSet.Contains(subproject ?? "")) continue;
                    // 直接按公共解析规则生成单据行，避免为每行往返一次字典、JSON 和明细集合。
                    string? Field(string path) => ProcurementText(EntityText(row, path));
                    decimal? Quantity(string path) => ParseDecimalValue(EntityText(row, path));
                    var lineId = Field("ID") ?? "";
                    var source = ValidateProcurementMovement(new U9ProcurementSourceRow(
                        organization, kind, lineId,
                        kind == "PR" ? lineId : kind == "PO" ? Field("SrcDocInfo.SrcDocLine.EntityID") : null,
                        Field(h + ".DocNo") ?? "", int.TryParse(Field("DocLineNo"), out var number) ? number : 0,
                        status, canceled, ParseDateTimeValue(Field(h + ".BusinessDate")),
                        Field(spec.Item) ?? "", Field(spec.Item.Replace("Code", "Name")) ?? "",
                        Field("ItemInfo.ItemID.SPECS"), Field("ItemInfo.ItemID.DescFlexField.PubDescSeg3"),
                        ProcurementText(projectCode), ProcurementText(projectName), ProcurementText(subproject),
                        kind == "PR" ? Quantity(spec.Quantity) ?? 0m : 0m, kind == "PR" ? Quantity("ApprovedQtyReqUOM") ?? 0m : 0m,
                        kind == "PO" ? Quantity(spec.Quantity) ?? 0m : 0m, kind == "PO" ? Quantity("TotalRecievedQtyTU") ?? 0m : 0m,
                        Field("PurchaseOrder.PurAdviceMemo"), kind == "PR" ? ParseDateTimeValue(Field("DeliveryDate")) : null, null)
                    {
                        OrderNetAmount = kind == "PO" ? Quantity("NetMnyAC") : null,
                        SourceCreatedAt = ParseDateTimeValue(Field(kind is "ISSUE" or "MISC" ? h + ".CreatedOn" : "CreatedOn")),
                        BuyerName = Field("PurchaseOrder.PurOper.Name"),
                        MovementDate = spec.Date is null ? null : EntityDate(row, spec.Date),
                        MovementQuantity = spec.Date is null ? null : Quantity(spec.Quantity),
                        MovementUnit = spec.Unit is null ? null : Field(spec.Unit)
                    });
                    if (!HasProcurementIdentity(source))
                        throw new PdmRuleException("U9C 采购明细缺少行标识、单号或料号，已保留上次快照。");
                    if (listScope is not null)
                    {
                        if (!selected!.Contains(source.MaterialCode))
                            throw new PdmRuleException("U9C 返回了清单范围外的料号，本次未更新。");
                        if (!listScope.ContainsProject(source.ProjectCode, source.Subproject, spec.Date is not null)
                            && !(kind == "PO" && prIds.Contains(source.SourcePrLineId ?? ""))) continue;
                    }
                    if (spec.Date is not null && source.MovementQuantity == 0) continue;
                    if (kind == "TRANSFER" && source.MovementQuantity <= 0) continue;
                    if (kind == "RCV" && !projectSet.Contains(projectCode?.Trim() ?? "") && !projectSet.Contains(subproject?.Trim() ?? ""))
                        throw new PdmRuleException("U9C采购入库明细超出项目范围，已保留上次快照。");
                    if (kind == "PR") prIds.Add(source.LineId);
                    if (kind == "PO") orders[source.LineId] = source;
                    if (kind == "RCV" && EntityText(row, "SrcPO.SrcDocLine.EntityType") == "UFIDA.U9.PM.PO.POLine"
                        && orders.TryGetValue(EntityText(row, "SrcPO.SrcDocLine.EntityID") ?? "", out var po) && po.MaterialCode == source.MaterialCode)
                        source = source with { SourcePoLineId = po.LineId };
                    output.Add(source);
                }
            }
        }
        var shipSize = Math.Clamp((procurementTuning ?? new()).ShipmentBatchSize, 1, 500);
        if (listScope is null && session.DeferredBatches == 0 &&
            session.Cycle is { Full: false, ReuseIssuedAsync: { } reuse })
        {
            await reuse(output, cancellationToken);
            var before = orders.Count;
            int requisitions = 0, receipts = 0, issues = 0;
            foreach (var row in output)
            {
                if (!row.RetainFromSnapshot.HasValue) continue;
                switch (row.RecordKind)
                {
                    case "PR": requisitions++; break;
                    case "PO": orders.Remove(row.LineId); break;
                    case "RCV": receipts++; break;
                    case "ISSUE" or "DIRECT" or "MISC": issues++; break;
                }
            }
            int Batches(int n) => (n + shipSize - 1) / shipSize;
            var omitted = before - orders.Count;
            session.Timings?.ReportReuse(new(requisitions, omitted, receipts, issues, omitted,
                Batches(before) - Batches(orders.Count)));
            U9SyncTrace.Count("跳过已完成采购交期", omitted);
        }
        if (orders.Count > 0)
        {
            var shipRows = new List<JsonElement>();

            int index = 0;
            foreach (var batch in orders.Keys.Chunk(shipSize))
            {
                var rows = await session.ReadBatchAsync(token => QueryPurchaseShipmentsAsync(baseUrl, session, batch, token, ++index,
                    (orders.Count + shipSize - 1) / shipSize), cancellationToken);
                if (rows is null) continue;
                shipRows.AddRange(rows);
            }
            using var mapping = session.Timings?.Measure("Map");
            var ships = shipRows.GroupBy(row => EntityText(row, "POLine.ID")!).ToDictionary(group => group.Key, group => group.ToArray());
            for (var i = 0; i < output.Count; i++)
                if (output[i].RecordKind == "PO" && ships.TryGetValue(output[i].LineId, out var deliveries))
                {
                    DateTimeOffset? Latest(string field) => deliveries.Select(row => EntityDate(row, field) ?? EntityDate(row, "DeliveryDate")).Max();
                    output[i] = output[i] with { DeliveryDate = Latest("DeliveryDate"), LatestDeliveryDate = Latest("PlanArriveDate") };
                }
        }
        if (session.DeferredBatches > 0) throw new ProcurementBatchesPendingException(session.DeferredBatches);
        return new(0, true, null, output);
    }

    // 每个实体的项目号和制番号独立分页。其他实体、来源补查、交期与快照仍按依赖顺序执行。
    private async Task<(T Project, T Seiban)> ReadScopeAsync<T>(
        Func<CancellationToken, Task<T>> byProject, Func<CancellationToken, Task<T>> bySeiban, CancellationToken ct)
    {
        if ((procurementTuning ?? new()).MaxConcurrentQueries < 2)
            return (await byProject(ct), await bySeiban(ct));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var project = byProject(stop.Token);
        if (project.IsCompleted) return (await project, await bySeiban(ct));
        var seiban = bySeiban(stop.Token);
        var completed = await Task.WhenAny(project, seiban);
        if (!completed.IsCompletedSuccessfully) await stop.CancelAsync();
        // 失败时等待两个分支退出，不把部分结果交给快照事务。
        await Task.WhenAll(project, seiban);
        return (await project, await seiban);
    }

    // 长串 OR 会超过 U9C 的 SQL 表达式限制，交期查询统一使用分批 IN。
    private Task<IReadOnlyList<JsonElement>> QueryPurchaseShipmentsAsync(
        string baseUrl, ProcurementReadSession session, string[] orderIds, CancellationToken ct, int batch = 1, int batches = 1)
    {
        var expected = orderIds.ToHashSet(StringComparer.Ordinal);
        return QueryProcurementEntityPagesAsync(baseUrl, session, "UFIDA.U9.PM.PO.POShipLine",
            ["ID", "POLine.ID", "DeliveryDate", "PlanArriveDate"],
            [new { Field = "POLine.ID", Operator = "in", Value = string.Join(',', orderIds) }], ct, "Ship", batch, batches,
            rows => rows.Any(row => !expected.Contains(EntityText(row, "POLine.ID") ?? ""))
                ? "U9C采购交期查询返回范围外明细或缺少采购行标识，已保留上次采购快照。" : null);
    }

    private sealed record ProcurementCondition(string Field, string Operator, string Value);
    private static ProcurementCondition ProcurementFilter(string field, params string[] values) =>
        new(field, values.Length == 1 ? "eq" : "in", string.Join(',', values));

    private async Task<IReadOnlyList<JsonElement>> QueryProcurementScopedEntitiesAsync(string baseUrl, ProcurementReadSession session,
        string entity, string[] fields, string[] codes, string subproject, string? linkedField, string[] linkedIds,
        object[] fixedFilters, string kind, CancellationToken ct)
    {
        using var phase = session.Timings?.Measure(kind);
        // 分字段查询，避免 U9C 在项目关联、制番号和来源行之间做跨表 OR。
        // 含逗号的历史编号只能单独等值匹配。每个条件独立分页，跨条件按行 ID 取并集。
        var limit = Math.Clamp((procurementTuning ?? new()).ScopeBatchSize, 1, 500);
        IEnumerable<string[]> Batches(IEnumerable<string> values) =>
            values.Where(value => !value.Contains(',')).Chunk(limit)
                .Concat(values.Where(value => value.Contains(',')).Select(value => new[] { value }));
        int batchIndex = 0, batchCount = 0;
        Task<IReadOnlyList<JsonElement>?> Read(string field, string[] values, string[] select, CancellationToken token) =>
            session.ReadBatchAsync(inner => QueryProcurementEntityPagesAsync(baseUrl, session, entity, select,
                [.. fixedFilters, ProcurementFilter(field, values)], inner,
                kind + (field == "Project.Code" ? ".Project" : field == subproject ? ".Seiban" : ".Source"), batchIndex, batchCount), token);

        var rows = new Dictionary<string, JsonElement>();
        var groups = Batches(codes).ToArray();
        batchCount = groups.Length;
        foreach (var batch in groups)
        {
            batchIndex++;
            var (projectRows, seibanRows) = await ReadScopeAsync(
                token => Read("Project.Code", batch, fields, token),
                token => Read(subproject, batch, fields, token), ct);
            // 不依赖返回先后，仍按项目号在前、制番号在后的顺序合并同一行。
            foreach (var row in projectRows ?? [])
                rows[EntityText(row, "ID")!] = row;
            foreach (var row in seibanRows ?? [])
                rows[EntityText(row, "ID")!] = row;
        }

        if (linkedField is not null && linkedIds.Length > 0)
        {
            // 请购转单和领料申请可能关联未填写项目号的行。先只取标识，已读明细无需再传。
            batchIndex = 0;
            batchCount = (linkedIds.Length + limit - 1) / limit;
            foreach (var batch in Batches(linkedIds))
            {
                batchIndex++;
                var links = await Read(linkedField, batch, ["ID"], ct);
                if (links is null) continue;
                var missing = links.Select(link => EntityText(link, "ID")!).Where(id => !rows.ContainsKey(id)).ToArray();
                if (missing.Length == 0) continue;
                var sources = batch.ToHashSet(StringComparer.Ordinal);
                foreach (var ids in Batches(missing))
                {
                    // 部分 U9C 版本可按来源行过滤出库单，但返回的来源字段为空。
                    // 补查时同时约束原来源和明细行号。归属仍由上层按实际返回的项目和来源证据判定。
                    var expected = ids.ToHashSet(StringComparer.Ordinal);
                    var details = await session.ReadBatchAsync(token => QueryProcurementEntityPagesAsync(baseUrl, session, entity, fields,
                        [.. fixedFilters, ProcurementFilter("ID", ids), ProcurementFilter(linkedField, batch)], token,
                        kind + ".Missing", batchIndex, batchCount, ValidateLinks), ct);
                    if (details is null) continue;
                    foreach (var row in details)
                        rows.Add(EntityText(row, "ID")!, row);

                    string? ValidateLinks(IReadOnlyList<JsonElement> details)
                    {
                        if (details.Any(row => !expected.Contains(EntityText(row, "ID")!) ||
                            (EntityText(row, linkedField) is { Length: > 0 } source && !sources.Contains(source))))
                            return "U9C采购关联明细超出查询范围或来源已变更，已保留上次快照。";
                        return details.Count != expected.Count ? "U9C采购关联明细读取不完整，已保留上次快照。" : null;
                    }
                }
            }
        }
        return rows.Values.ToArray();
    }

    private sealed class ProcurementReadSession(string token, Func<CancellationToken, Task<string>>? renew = null,
        Action? pageRead = null, int pageSize = 200, U9ProcurementTimings? timings = null,
        ProcurementReadCycle? cycle = null, bool useVersionIndex = true)
    {
        public sealed class Lease(string value) { public string Token { get; } = value; }
        private Lease current = new(token);
        private readonly SemaphoreSlim renewal = new(1, 1);
        private int pagesRead;
        private int deferredBatches;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> entityQueries = new(StringComparer.Ordinal);
        private sealed record FailedPage(string Entity, int Page);
        private FailedPage? failure;
        public Lease Current => Volatile.Read(ref current);
        public Func<CancellationToken, Task<string>>? Renew { get; } = renew;
        public int PageSize { get; } = pageSize;
        public ProcurementReadCycle? Cycle { get; } = cycle;
        public U9PurchaseOrderReadShare.Reader? PurchaseOrders { get; init; }
        public volatile bool SharedOrderProjectionUnsupported;
        public bool LeaveOrderHandoff { get; set; }
        public bool Versioned { get; } = useVersionIndex && cycle is not null;
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Unsupported { get; } = new();
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> UnsupportedDates { get; } = new();
        public U9ProcurementTimings? Timings { get; } = timings;
        public string? Entity => failure?.Entity;
        public int Page => failure?.Page ?? 0;
        public int PagesRead => pagesRead;
        public int DeferredBatches => Volatile.Read(ref deferredBatches);

        public bool CanDefer(CancellationToken ct) => Cycle?.DeferUnavailableBatches == true && !ct.IsCancellationRequested;

        public void BeginEntity() => entityQueries.Clear();

        public void TrackQuery(string key)
        {
            if (Cycle?.CheckpointsEnabled == true) entityQueries.TryAdd(key, 0);
        }

        public Task ResetEntityAsync(CancellationToken ct) => Cycle is { CheckpointsEnabled: true } state && !entityQueries.IsEmpty
            ? state.Store.ResetCheckpointsAsync(state, entityQueries.Keys.ToArray(), ct) : Task.CompletedTask;

        public void DeferBatch()
        {
            Interlocked.Increment(ref deferredBatches);
            Timings?.DeferredBatch();
            U9SyncTrace.Count("待补读的采购批次", 1);
        }

        public async Task<IReadOnlyList<JsonElement>?> ReadBatchAsync(Func<CancellationToken, Task<IReadOnlyList<JsonElement>>> read,
            CancellationToken ct)
        {
            try { return await read(ct); }
            catch (ProcurementPageUnavailableException) when (CanDefer(ct))
            {
                DeferBatch();
                return null;
            }
        }

        public void ReportActivity() => pageRead?.Invoke();

        public void CompletePage()
        {
            Interlocked.Increment(ref pagesRead);
            ReportActivity();
        }

        public void RecordFailure(string entity, int page) =>
            Interlocked.CompareExchange(ref failure, new FailedPage(entity, page), null);

        // 两个请求可能同时收到过期提示。只对同一代令牌续期一次，另一请求复用新令牌重发本页。
        public async Task RenewOnceAsync(Lease expired, U9ProcurementTimings.Measurement? timing, CancellationToken ct)
        {
            await renewal.WaitAsync(ct);
            try
            {
                if (current != expired) return;
                timing?.Renew();
                using var measure = Timings?.Measure("Renew");
                Volatile.Write(ref current, new Lease(await Renew!(ct)));
            }
            finally { renewal.Release(); }
        }
    }

    private Task<IReadOnlyList<JsonElement>> QueryProcurementEntityPagesAsync(string baseUrl, string token,
        string entity, string[] fields, object[] filters, CancellationToken cancellationToken) =>
        QueryProcurementEntityPagesAsync(baseUrl, new ProcurementReadSession(token), entity, fields, filters, cancellationToken);

    private async Task<IReadOnlyList<JsonElement>> QueryProcurementEntityPagesAsync(string baseUrl, ProcurementReadSession session,
        string entity, string[] fields, object[] filters, CancellationToken cancellationToken, string? stage = null, int batch = 1, int batches = 1,
        Func<IReadOnlyList<JsonElement>, string?>? validateResult = null)
    {
        var result = new List<JsonElement>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var timing = stage is null ? null : session.Timings?.Measure(stage);
        using var shared = session.Timings is null && stage is not null ? U9SyncTrace.Stage(stage) : null;
        var query = new ProcurementPageQuery(entity, fields, filters, stage, batch, batches, session);
        session.TrackQuery(query.Key);
        var page = 1;
        ProcurementPageUnavailableException? pending = null;
        var previousPageFailed = false;
        var replayedRows = false;
        try
        {
            for (; ; page++)
            {
                // 同一槽位和查询页只取一次。旧轮次（含旧版解除绑定的页）必须先经 U9C 清单核对。
                var state = session.Cycle;
                var resuming = state is { Resuming: true, CheckpointsEnabled: true };
                var stored = state is not null && (resuming || !state.Full && query.Versioned)
                    ? await state.Store.FindPageAsync(state, query.Key, page, cancellationToken) : null;
                var sameCycle = resuming && stored?.CycleId == state!.CycleId;
                var cached = sameCycle ? UnpackPage<JsonElement[]>(stored) : null;
                JsonElement[] rows;
                ProcurementStoredPage? unchanged = null;
                string? splitKey = null;
                if (cached is not null)
                {
                    rows = cached;
                    replayedRows |= rows.Length > 0;
                    session.Timings?.ReplayCheckpoint(1, rows.Length);
                    session.CompletePage();
                    U9SyncTrace.Count("直接续读已保存的采购页", rows.Length, 1);
                }
                else
                {
                    try
                    {
                        (rows, unchanged, splitKey) = await ReadRecoverablePageAsync(baseUrl, session, query, page,
                            sameCycle || !query.Versioned ? null : stored, timing, cancellationToken);
                    }
                    catch (ProcurementPageUnavailableException error) when (session.Cycle?.DeferUnavailableBatches == true)
                    {
                        RecordPageFailure(error);
                        pending ??= error;
                        // 一页失败后尝试下一页。连续两页均失败时把后续交给下一轮，避免在未知末页的情况下反复请求。
                        if (previousPageFailed && !error.KnownGap) break;
                        previousPageFailed = !error.KnownGap;
                        continue;
                    }
                    if (session.Timings is null && stage is not null) U9SyncTrace.Count(stage, rows.Length, 1);
                }
                previousPageFailed = false;
                // 跨页移动可能不改变总条数，也可能没有重复 ID。不能混用旧页的新边界与同轮已冻结的页。
                if (state is { Resuming: true } && (query.TotalChanged || replayedRows && query.MembershipChanged))
                {
                    await state.Store.ResetCheckpointAsync(state, query.Key, cancellationToken);
                    throw new ProcurementPageUnavailableException("核对旧断点时分页范围发生变化，仅该查询批次待重新读取。");
                }
                foreach (var row in rows)
                {
                    var id = EntityText(row, "ID");
                    if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                    {
                        if (session.Cycle is { DeferUnavailableBatches: true } inconsistent)
                        {
                            if (inconsistent.CheckpointsEnabled)
                                await inconsistent.Store.ResetCheckpointAsync(inconsistent, query.Key, cancellationToken);
                            throw new ProcurementPageUnavailableException("U9C采购分页存在重复行，本查询批次待补读。");
                        }
                        throw new PdmRuleException($"U9C采购实体分页返回空或重复ID：{entity}；保留上一份快照。");
                    }
                    result.Add(row);
                }
                if (cached is null && session.Cycle is { } cycle)
                {
                    if (unchanged is not null)
                        await cycle.Store.TouchPageAsync(cycle, query.Key, page, unchanged, cancellationToken);
                    else if (cycle.CheckpointsEnabled || query.Versioned && rows.Length > 0 && rows.All(row => HasVersion(row)))
                        await cycle.Store.SavePageAsync(cycle, query.Key, page, PackPage(rows), cancellationToken);
                    // 完整页已校验并持久化后再清理拆分断点，中断时优先复用完整页。
                    if (splitKey is not null)
                        await cycle.Store.ResetCheckpointAsync(cycle, splitKey, cancellationToken);
                }
                if (rows.Length < session.PageSize) break;
            }
            if (pending is null && validateResult?.Invoke(result) is { } message)
            {
                if (!session.CanDefer(cancellationToken)) throw new PdmRuleException(message);
                if (session.Cycle is { CheckpointsEnabled: true } incomplete)
                    await incomplete.Store.ResetCheckpointAsync(incomplete, query.Key, cancellationToken);
                throw new ProcurementPageUnavailableException(message);
            }
        }
        catch (Exception error)
        {
            RecordPageFailure(error);
            throw;
        }
        if (pending is not null) throw pending;
        return result;

        void RecordPageFailure(Exception error)
        {
            timing?.FailedPage(page, batch, batches);
            session.RecordFailure(entity, page);
            if (error is ProcurementPageUnavailableException deferred)
                logger?.LogWarning("U9C 采购明细批次待补读，实体 {Entity}，第 {Batch} 批第 {Page} 页，接口状态 {Code}。",
                    entity, batch, page, deferred.SourceCode);
        }
    }

    // 这里只处理固定实体读取的网络重试。令牌续期由上层根据 U9C 业务返回码发起。
    private async Task<HttpResponseMessage> ReadCommonEntityPageAsync(
        string baseUrl, string token, string payload, CancellationToken cancellationToken,
        U9ProcurementTimings.Measurement? timing = null, int page = 0, bool deferTimeout = false)
    {
        var endpoint = BuildEndpoint(baseUrl, "/webapi/CommonEntity/Query");
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("token", Required(token, "U9C Token"));
            var policy = U9SyncTrace.ActivePolicy;
            var canRetry = attempt < (policy?.RequestRetries ?? ProcurementPageRetryDelays.Length);
            var started = Stopwatch.GetTimestamp();
            long bytes = 0;
            try
            {
                var response = await SendWithDeadlineAsync(request, cancellationToken);
                bytes = response.Content.Headers.ContentLength ?? 0;
                if (!canRetry || response.Headers.RetryAfter is not null
                    || response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway
                        or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
                    return response;
                response.Dispose();
            }
            catch (HttpRequestException exception) when (canRetry && exception.HttpRequestError is
                HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded)
            {
                // HttpClient 已缓冲响应，尚未消费或追加本页的任何行。
            }
            catch (OperationCanceledException) when (canRetry && !cancellationToken.IsCancellationRequested)
            {
                // A configured request timeout can be retried for this read. Cancellation of the whole run still propagates.
            }
            catch (OperationCanceledException) when (deferTimeout && !cancellationToken.IsCancellationRequested)
            {
                throw new ProcurementPageUnavailableException("U9C采购明细单次请求超时，本查询批次待补读。");
            }
            finally
            {
                timing?.Request(page, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, bytes);
            }
            var delay = policy is null ? ProcurementPageRetryDelays[attempt]
                : TimeSpan.FromMilliseconds(Math.Min(30000, policy.RequestRetryMilliseconds * Math.Pow(4, attempt)));
            timing?.Retry((long)delay.TotalMilliseconds);
            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool TryGetEntityProperty(JsonElement row, string name, out JsonElement value) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out value) || TryGet(row, name, out value);

    private static string? EntityText(JsonElement row, string path)
    {
        if (!path.Contains('.'))
        {
            if (!TryGetEntityProperty(row, path, out row)) return null;
        }
        else
        {
            foreach (var part in path.Split('.'))
                if (!TryGetEntityProperty(row, part, out row)) return null;
        }
        return row.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : row.ToString();
    }
    private static string? ProcurementText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTimeOffset? EntityDate(JsonElement row, string path) =>
        ParseWarehouseDate(ProcurementText(EntityText(row, path)));

    private static int ProcurementStatus(string kind, string? value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) return number;
        return (kind, value) switch {
            ("PR" or "PO" or "ISSUE", "开立") => 0, ("PR" or "PO", "核准中" or "审核中") => 1,
            ("PR" or "PO", "已核准") => 2, ("PR" or "PO", "自然关闭") => 3,
            ("PR" or "PO", "短缺关闭") => 4, ("PR" or "PO", "超额关闭") => 5,
            ("RCV", "已入库") => 4, ("RCV", "业务关闭") => 5,
            ("ISSUE", "已审核") => 2, ("ISSUE", "已关闭") => 3,
            ("MISC" or "TRANSFER", "已核准") => 2,
            _ => throw new PdmRuleException($"U9C采购实体返回未识别状态：{kind}/{value}；保留上一份快照。")
        };
    }
}
