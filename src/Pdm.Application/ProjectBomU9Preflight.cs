using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProjectBomU9SyncService
{
    private static bool IsLongLead(ReleaseScope scope, ProjectBomHeaderKind kind) => (scope, kind) switch
    {
        (ReleaseScope.StandardLongLead, ProjectBomHeaderKind.Standard) or
        (ReleaseScope.NonStandardLongLead, ProjectBomHeaderKind.NonStandard) or
        (ReleaseScope.ElectricalLongLead, ProjectBomHeaderKind.Electrical) => true,
        _ => false
    };

    private static string? InactiveReason(PdmMaterial material) => (material.IsArchived, material.U9IsEffective) switch
    {
        (true, false) => "PLM 和 U9C 均已停用",
        (true, _) => "PLM 已停用",
        (false, false) => "U9C 已停用",
        _ => MaterialMasterReconciliation.UsageBlocker(material)
    };

    private sealed record Resolution(List<U9SyncBlocker> Issues, List<U9BomComponentCommand> Components, List<U9BomIdentity> Identities);

    private async Task<Resolution> ResolveRowsAsync(IReadOnlyList<BomItem> items, ProjectBomHeaderKind kind, CancellationToken ct,
        HashSet<string>? historical = null)
    {
        // The released material code is frozen (including the code assigned at non-standard
        // approval). Resolving by the mutable work-item link can send a later replacement.
        var result = new Resolution([], [], []);
        var found = new List<PdmMaterial>();
        foreach (var codes in items.Select(i => i.DrawingNumber.Trim()).Concat(historical ?? []).Where(code => code.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Chunk(500))
            found.AddRange(await materials.FindMaterialsByCodesAsync(codes, ct));
        if (historical is not null)
            foreach (var material in found)
                if (!string.IsNullOrWhiteSpace(material.U9ItemCode)) historical.Add(material.U9ItemCode.Trim());
        var byCode = found.ToLookup(m => m.MaterialCode.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var row in items.OrderBy(i => i.Sequence).ThenBy(i => i.Id))
        {
            var matches = byCode[row.DrawingNumber.Trim()].ToArray();
            var material = matches.Length == 1 ? matches[0] : null;
            var reason = row.IsHistoricalRestricted ? HistoricalReleaseGuard.Issue(row)
                : row.IsManualUnmatched || row.IsPendingClassification || !row.IsComplete
                ? "尚未完成分类或料号确认"
                : matches.Length > 1 ? "冻结料号对应多份主档，请人工复核"
                : material is null ? "尚未生成料品料号（缺料号）"
                : InactiveReason(material) is { } inactive ? inactive
                : material.ApprovalStatus != MaterialApprovalStatus.Approved ? "料品尚未批准"
                : !material.U9SyncConfirmed || string.IsNullOrWhiteSpace(material.U9ItemCode) ? "尚未取得U9C正式料号"
                : !U9UnitCatalog.TryNormalizeBomUnit(row.Unit, out var unit) ||
                    !U9UnitCatalog.TryNormalizeBomUnit(material.UnitCode, out var masterUnit) || unit != masterUnit
                    ? "冻结单位与料品主档不一致" : null;
            if (reason is not null)
            {
                result.Issues.Add(new(row.Sequence, CategoryLabel(kind), row.DrawingNumber, row.Name, reason,
                    BomItemId: row.Id, Kind: kind.ToString()));
                continue;
            }
            var code = OfficialCode(material!);
            var normalized = U9UnitCatalog.NormalizeBomUnit(row.Unit);
            result.Identities.Add(new(material!.Id, material.MaterialCode.Trim(), code, normalized));
            result.Components.Add(new((result.Components.Count + 1) * 10, code, row.Quantity, normalized, Remark: row.Remark));
        }
        var merged = result.Components.GroupBy(row => (row.ItemCode, row.IssueUomCode))
            .Select((group, index) => group.First() with { Sequence = (index + 1) * 10, UsageQty = group.Sum(row => row.UsageQty) }).ToList();
        return result with { Components = merged, Identities = result.Identities.Distinct().ToList() };
    }

    private async Task<string?> ConfigurationIssueAsync(CancellationToken ct)
    {
        var config = await materials.GetIntegrationConfigurationAsync(ct);
        return new[] { config.BaseUrl, config.EnterpriseCode, config.OrganizationCode, config.ClientId, config.ClientSecretCiphertext,
            config.UserCode, config.BomCreatePath, config.BomModifyPath, config.BomQueryPath }.Any(string.IsNullOrWhiteSpace)
            ? "U9C 连接或 BOM 接口尚未配置完整，请联系系统管理员。"
            : !config.WriteEnabled ? "U9C 写入未启用，请联系系统管理员。" : null;
    }

    public async Task<IReadOnlyList<U9SyncBlocker>> ListU9SyncBlockersAsync(Guid projectId, CancellationToken ct,
        Guid? releasePackageId = null, Func<BomKind, bool>? canView = null, Func<ReleasePackage, bool>? canReadRelease = null)
    {
        ReleasePackage? package = null;
        if (releasePackageId.HasValue)
        {
            package = await repository.FindReleasePackageAsync(releasePackageId.Value, ct);
            if (package?.ProjectId != projectId) throw new PdmNotFoundException("当前项目未找到该发布包。");
            if (package.Scope is ReleaseScope.Nameplate or ReleaseScope.ElectricalDrawing) return [];
            if (canReadRelease?.Invoke(package) == false)
                throw new UnauthorizedAccessException("当前账号无权查看该发布包。");
        }
        var blockers = new List<U9SyncBlocker>();
        var applicable = new HashSet<ProjectBomHeaderKind>();
        foreach (var kind in new[] { ProjectBomHeaderKind.Standard, ProjectBomHeaderKind.NonStandard, ProjectBomHeaderKind.Electrical })
        {
            if (package is not null && package.Scope != ReleaseScope.LegacyCombined &&
                !PackageMatchesKind(package.Scope, kind) && !IsLongLead(package.Scope, kind) && !MatchesOutside(package, kind)) continue;
            if (canView?.Invoke(BomKindFor(kind)) == false)
            {
                if (package is not null && package.Scope != ReleaseScope.LegacyCombined)
                    throw new UnauthorizedAccessException("当前账号无权查看该类别的 BOM。");
                continue;
            }
            applicable.Add(kind);
            IReadOnlyList<BomItem> rows;
            if (package is null) rows = (await ApprovedCategoryItemsAsync(projectId, kind, ct)).Items;
            else
            {
                // Supplement snapshots already include unchanged lines and omit confirmed removals.
                var removed = package.ConfirmedRemovedBomItemIds.ToHashSet();
                rows = EffectiveItems(CategorySnapshot(package, kind)).Where(i => !removed.Contains(i.Id))
                    .Select(i => i with { Quantity = package.DemandQuantity(i) })
                    .Where(i => package.SetSelection?.DemandQuantities is null || i.Quantity != 0).ToArray();
            }
            var resolution = await ResolveRowsAsync(rows, kind, ct);
            blockers.AddRange(resolution.Issues.Select(issue => issue with { ReleasePackageId = releasePackageId }));
        }
        if (applicable.Count == 0) return blockers;
        var headers = (await repository.ListProjectBomHeaderBindingsAsync(projectId, ct))
            .Where(binding => applicable.Contains(binding.Kind)).ToArray();
        if (headers.Length != 0)
        {
            var masters = (await materials.FindMaterialsByIdsAsync(headers.Select(b => b.MaterialId).ToArray(), ct))
                .ToDictionary(m => m.Id);
            foreach (var header in headers)
                if (masters.TryGetValue(header.MaterialId, out var master) && InactiveReason(master) is { } reason)
                    blockers.Add(new(0, CategoryLabel(header.Kind), master.MaterialCode, "BOM 表头料号",
                        reason, releasePackageId, Kind: header.Kind.ToString()));
        }
        if (await ConfigurationIssueAsync(ct) is { } message)
            blockers.Insert(0, new(0, "U9配置", "", "U9配置", message, releasePackageId, Kind: "Configuration"));
        return blockers;
    }

    public async Task<IReadOnlyList<U9BomHistoryRow>> ReadHistoryAsync(Guid projectId, Func<BomKind, bool> canView, CancellationToken ct)
    {
        var result = new List<U9BomHistoryRow>();
        if (!canView(BomKind.Standard) && !canView(BomKind.Electrical)) return result;
        if (await ConfigurationIssueAsync(ct) is { } message)
            result.Add(new("Configuration", "", "NotConfigured", message, null, [], [], "", ""));
        var delivery = deliveryStore is null ? [] : await deliveryStore.ListProjectAsync(projectId, ct);
        var ledgers = await ((IU9BomLedgerStore)repository).ReadBomLedgersAsync(projectId, ct);
        var packages = await repository.ListReleasePackagesAsync(projectId, ct);
        var numbers = packages.ToDictionary(p => p.Id, p => p.Number);
        string[] PackageNumbers(IEnumerable<Guid> ids) => ids.Where(numbers.ContainsKey).Select(id => numbers[id]).Distinct().ToArray();
        foreach (var kind in new[] { ProjectBomHeaderKind.Standard, ProjectBomHeaderKind.NonStandard, ProjectBomHeaderKind.Electrical })
        {
            if (!canView(BomKindFor(kind))) continue;
            var records = ledgers.Where(r => r.Key.Kind == kind).ToArray();
            foreach (var row in records)
                result.Add(new(kind.ToString(), row.Key.ItemCode, row.Pending is not null ? "Unknown" : "Verified",
                    row.Pending is not null ? "上次写入未完成回查，请人工复核。" : "已有核实回执，仅代表上次回查。",
                    row.VerifiedAt, row.Source?.ReleasePackageIds ?? [], row.Pending?.Source?.ReleasePackageIds ?? [],
                    row.Key.Organization, row.Key.Version)
                {
                    ManagedRows = row.Rows.Select(r => new U9BomHistoryItem(r.Sequence!.Value, r.ItemCode!, r.UsageQty!.Value, r.IssueUomCode!)).ToArray(),
                    PendingChanges = row.Pending?.Changes.Components.Select(r => new U9BomHistoryItem(r.Sequence, r.ItemCode, r.UsageQty, r.IssueUomCode, r.IsDelete)).ToArray() ?? [],
                    PackageNumbers = PackageNumbers((row.Source?.ReleasePackageIds ?? []).Concat(row.Pending?.Source?.ReleasePackageIds ?? []))
                });
            var receipts = delivery.Where(r => r.State.U9.ContainsKey(kind.ToString())).ToArray();
            var known = receipts.Select(r => r.State.ReleasePackageId).ToHashSet();
            foreach (var receipt in receipts)
            {
                var status = receipt.State.U9[kind.ToString()];
                if (status.State == "Succeeded" || records.Any(r => r.Pending?.Source?.ReleasePackageIds.Contains(receipt.State.ReleasePackageId) == true)) continue;
                var state = status.State switch { "Unknown" => "Unknown", "Failed" => "Failed", _ => "Pending" };
                result.Add(new(kind.ToString(), "", state, status.Message, null, [], [receipt.State.ReleasePackageId], "", "A1")
                    { PackageNumbers = [receipt.State.PackageNumber] });
            }
            var unverified = packages.Where(p => p.State == ReleasePackageState.Published &&
                    (PackageMatchesKind(p.Scope, kind) || IsLongLead(p.Scope, kind) || MatchesOutside(p, kind)))
                .Where(p => !known.Contains(p.Id) && !records.Any(r => r.Source?.ReleasePackageIds.Contains(p.Id) == true ||
                    r.Pending?.Source?.ReleasePackageIds.Contains(p.Id) == true)).Select(p => p.Id).ToArray();
            if (unverified.Length > 0)
                result.Add(new(kind.ToString(), "", "Unverified", "当前基线不涵盖这些历史包，请对照原回执核实。", null, [], unverified, "", "A1") { PackageNumbers = PackageNumbers(unverified) });
        }
        return result;
    }
}
