using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class U9RequestException(string message, int? statusCode = null, bool timedOut = false) : PdmRuleException(message)
{
    public int? StatusCode { get; } = statusCode;
    public bool TimedOut { get; } = timedOut;
}

public sealed class U9BomWriteService(
    IMaterialRepository materials,
    IPdmRepository repository,
    IU9OpenApiClient writeClient,
    IU9BomQueryClient queryClient,
    IU9SecretProtector secretProtector,
    TimeProvider timeProvider,
    HistoricalBomProtectionService? historyProtection = null)
{
    private sealed record ReconciledCommand(
        U9BomWriteCommand Command,
        IReadOnlyList<U9BomQuantityReconciliation> Quantities);

    internal async Task<U9BomLedgerKey> LedgerKeyAsync(Guid projectId, ProjectBomHeaderKind kind, string code, CancellationToken ct)
    {
        var context = await LoadContextAsync(ct);
        return new(projectId, kind, context.EnterpriseCode, context.OrganizationCode, code, "A1");
    }

    internal async Task<DateOnly?> GetEffectiveDateAsync(string itemCode, CancellationToken cancellationToken)
    {
        var context = await LoadContextAsync(cancellationToken);
        var result = await QueryAsync(context, itemCode, "A1", cancellationToken);
        var matches = result.Boms.Where(bom => bom.ItemCode == itemCode && bom.BomVersionCode == "A1").ToArray();
        if (matches.Length > 1) throw new PdmRuleException("主项目存在多张A1 BOM，无法确定统一生效日期，请核对U9C。");
        if (matches.Length == 0) return null;
        return matches[0].EffectiveDate is { } date ? DateOnly.FromDateTime(date.DateTime)
            : throw new PdmRuleException("主项目BOM缺少生效日期，请在U9C确认后重试。");
    }

    public async Task<U9BomWritePreview> PreviewAsync(
        U9BomWriteCommand command,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await DemandPermissionAsync(actor, role, cancellationToken);
        return (await PrepareAsync(command, false, cancellationToken)).Preview;
    }

    internal async Task<U9BomWritePreview> PreviewUpsertAsync(
        U9BomWriteCommand command, CancellationToken cancellationToken) =>
        (await PrepareAsync(command, true, cancellationToken)).Preview;

    private async Task CheckRestrictedComponentsAsync(U9BomWriteCommand command, WriteContext context, CancellationToken ct)
    {
        if (command.Components.Count == 0 || repository is not IHistoricalBomWriteRestrictions restrictions) return;
        var codes = command.Components.Select(item => item.ItemCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (await restrictions.ContainsRestrictedComponentsAsync(context.EnterpriseCode, context.OrganizationCode,
                command.ItemCode, command.BomVersionCode, codes, ct))
            throw new PdmRuleException("本次写入包含历史基线中的已归档物料或虚拟件，请先核对来源，不能下发 U9。");
    }

    private async Task<(U9BomWritePreview Preview, U9BomWriteCommand Command, WriteContext Context, string Token)> PrepareAsync(
        U9BomWriteCommand command, bool upsert, CancellationToken ct)
    {
        var normalized = Normalize(upsert ? command with { Operation = U9BomWriteOperation.Create } : command);
        var context = await LoadContextAsync(ct);
        await CheckRestrictedComponentsAsync(normalized, context, ct);
        var auth = await AuthenticateAsync(context, ct);
        var current = await ReadWriteTargetAsync(context, normalized, ct, auth.Token);
        if (upsert) normalized.Session?.ReadCurrent(current);
        if (historyProtection is not null) await historyProtection.CheckWriteAsync(normalized, current, ct);
        if (upsert && FindMatching(current, normalized) is not null)
            normalized = normalized with { Operation = U9BomWriteOperation.Modify };
        normalized = WithLedgerBaseline(normalized, context, current);
        var reconciliation = ReconcileComponentTotals(normalized, current);
        normalized = reconciliation.Command;
        ValidateCurrent(normalized, current);
        normalized = await ResolveNewDatesAsync(normalized, current, context, auth.Token, ct);
        var preview = BuildPreview(context, normalized, current, reconciliation.Quantities);
        normalized.Session?.CheckRetry(preview.RequestSha256, TargetFingerprint(context));
        return (preview, normalized, context, auth.Token);
    }

    private async Task<U9BomWriteCommand> ResolveNewDatesAsync(U9BomWriteCommand command, U9BomQueryResult current,
        WriteContext context, string token, CancellationToken ct)
    {
        var header = FindMatching(current, command);
        var existing = (header?.Components ?? []).Where(row => row.IsDelete != true)
            .Select(row => row.Sequence).ToHashSet();
        bool NewRow(U9BomComponentCommand row) => !row.IsDelete && !existing.Contains(row.Sequence);
        var codes = command.Components.Where(NewRow).Select(row => row.ItemCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (header is not null && codes.Count == 0) return command;

        // Only new records need dates. Never change a historical header or a prior quantity line.
        codes.Insert(0, command.ItemCode);
        var items = await queryClient.QueryBomItemValidityAsync(context.BaseUrl, token, context.OrganizationCode, codes, ct);
        U9BomItemValidity Resolve(string code, DateOnly from, DateOnly until)
        {
            if (!items.TryGetValue(code, out var item))
                throw new PdmRuleException($"未查到 U9C 料号 {code} 的有效期，已停止同步，请核对料品主档。");
            var first = from > item.EffectiveDate ? from : item.EffectiveDate;
            var last = until < item.DisableDate ? until : item.DisableDate;
            if (first > last || last < DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime))
                throw new PdmRuleException($"料号 {code} 已失效或与 BOM 没有共同有效期，请核对 U9C 料品主档。");
            return new(first, last);
        }

        // Appending to an existing BOM still inherits the project date, not the existing header's creation date.
        var start = command.EffectiveDate ?? DefaultEffectiveDate;
        var end = command.DisableDate ?? DateOnly.MaxValue;
        if (header?.DisableDate is { } oldEnd && DateOnly.FromDateTime(oldEnd.DateTime) < end)
            end = DateOnly.FromDateTime(oldEnd.DateTime);
        var parent = Resolve(command.ItemCode, start, end);
        var components = command.Components.Select(row =>
        {
            if (!NewRow(row)) return row;
            var child = Resolve(row.ItemCode,
                row.EffectiveDate is { } first && first > parent.EffectiveDate ? first : parent.EffectiveDate,
                row.DisableDate is { } last && last < parent.DisableDate ? last : parent.DisableDate);
            return row with { EffectiveDate = child.EffectiveDate, DisableDate = child.DisableDate };
        }).ToArray();
        return command with
        {
            EffectiveDate = parent.EffectiveDate,
            DisableDate = parent.DisableDate,
            Components = components
        };
    }

    private static readonly DateOnly DefaultEffectiveDate = new(2000, 1, 1);

    public async Task<U9BomWriteExecution> ExecuteAsync(
        U9BomWriteCommand command,
        string requestSha256,
        string confirmation,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await DemandPermissionAsync(actor, role, cancellationToken);
        return await ExecuteCoreAsync(command, requestSha256, confirmation, actor, cancellationToken);
    }

    internal Task<U9BomWriteExecution> ExecuteAuthorizedAsync(
        U9BomWriteCommand command,
        string requestSha256,
        string confirmation,
        string actor,
        CancellationToken cancellationToken) =>
        ExecuteCoreAsync(command, requestSha256, confirmation, actor, cancellationToken);

    internal Task<U9BomWriteExecution> ExecuteApprovalAutomationAsync(
        U9BomWriteCommand command,
        U9BomWritePreview preview,
        string actor,
        CancellationToken cancellationToken) =>
        ExecuteCoreAsync(command, preview.RequestSha256, preview.RequiredConfirmation, actor, cancellationToken);

    private async Task<U9BomWriteExecution> ExecuteCoreAsync(
        U9BomWriteCommand command,
        string requestSha256,
        string confirmation,
        string actor,
        CancellationToken cancellationToken)
    {
        var (preview, normalized, context, token) = await PrepareAsync(command, false, cancellationToken);
        if (!string.Equals(preview.RequestSha256, Required(requestSha256, "请求SHA-256"), StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("BOM请求已变化，请重新生成预览后再确认。");
        if (!string.Equals(preview.RequiredConfirmation, confirmation?.Trim(), StringComparison.Ordinal))
            throw new PdmRuleException($"确认文字不正确，请输入“{preview.RequiredConfirmation}”。");

        if (context != await LoadContextAsync(cancellationToken))
            throw new U9BomReviewRequiredException("U9C 配置已变化，请重新生成预览。");
        var current = await ReadWriteTargetAsync(context, normalized, cancellationToken, token);
        if (normalized.Session?.PendingCreate == true && current.Boms.Count != 0)
            throw new U9BomReviewRequiredException("写入前已查到该母件的 BOM，已停止补建，请刷新核对。");
        // Use exactly the dated rows included in the confirmed request and its verification ledger.
        normalized.Session?.ValidateRows(current, context.EnterpriseCode, context.OrganizationCode);
        if (!string.Equals(Fingerprint(current), preview.BaselineSha256, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("BOM在确认后已被其他客户端修改，请重新生成预览。");
        await CheckRestrictedComponentsAsync(normalized, context, cancellationToken);
        if (preview.ModifiedComponentCount > 0 || preview.DeletedComponentCount > 0)
            await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
                "u9.bom.before-change", nameof(U9BomReference), $"{normalized.ItemCode}/{normalized.BomVersionCode}",
                JsonSerializer.Serialize(new { Before = current, Changes = preview.ComponentChanges, preview.RequestSha256 })), cancellationToken);
        if (command.Session is { } session)
            await session.BeginAsync(normalized, current, preview.RequestSha256, TargetFingerprint(context), cancellationToken);
        U9BusinessBatchResult write;
        U9BomQueryResult verification;
        U9BusinessBatchResult? response = null;
        var phase = "写入";
        try
        {
            if (preview.ModifiedComponentCount > 0 || preview.DeletedComponentCount > 0)
                (write, verification) = await ExecuteControlledStepsAsync(context, token, normalized, current, preview, actor, cancellationToken);
            else
            {
                write = response = await writeClient.PostBatchAsync(
                    context.BaseUrl, preview.Path, token, preview.RequestPreview, cancellationToken);
                EnsureWriteSucceeded(write, "写入");
                phase = "写入后回查";
                verification = await QueryAsync(context, normalized.ItemCode, normalized.BomVersionCode, cancellationToken);
            }
            phase = "写入后核对";
            VerifyResult(normalized, current, verification);
        }
        catch (Exception error) when (command.Session?.PendingCreate == true && !cancellationToken.IsCancellationRequested)
        {
            var rejected = response is not null && (response.ResponseCode != 0 || response.Rows.Any(row => !row.IsSuccess));
            var httpCode = error is U9RequestException request ? request.StatusCode : (int?)(error as HttpRequestException)?.StatusCode;
            var reason = rejected ? $"U9C 拒绝创建 BOM（返回码 {response!.ResponseCode}），请核对接口日志。"
                : httpCode.HasValue ? $"U9C BOM {phase}请求失败（HTTP {httpCode}），请核对接口日志。"
                : error is TimeoutException or OperationCanceledException or U9RequestException { TimedOut: true } ? $"U9C BOM {phase}超时。"
                : error is HttpRequestException or U9RequestException ? $"U9C BOM {phase}通信异常。"
                : phase == "写入后核对" ? "U9C 回查结果与已审批的 BOM 不一致。"
                : $"U9C BOM {phase}未获得完整回执。";
            await command.Session.RecordCreateFailureAsync(reason, rejected || httpCode is >= 400 and < 500, cancellationToken);
            throw;
        }
        if (command.Session is not null)
            await command.Session.ConfirmAsync(verification, cancellationToken);
        var executedAt = timeProvider.GetUtcNow();
        await repository.AppendAuditAsync(new AuditEntry(
            Guid.NewGuid(), executedAt, actor, $"u9.bom.{command.Operation.ToString().ToLowerInvariant()}",
            nameof(U9BomReference), $"{normalized.ItemCode}/{normalized.BomVersionCode}",
            $"已执行U9C BOM{OperationName(normalized.Operation)}；A1固定版本；新增{preview.AddedComponentCount}项，修改{preview.ModifiedComponentCount}项，删除{preview.DeletedComponentCount}项；U9C历史保留{preview.RetainedHistoricalComponentCount}项；接口{preview.Path}；请求SHA-256 {preview.RequestSha256}；自动回查通过。"), cancellationToken);
        return new(preview, write, verification, executedAt);
    }

    private async Task<(U9BusinessBatchResult Write, U9BomQueryResult Verification)> ExecuteControlledStepsAsync(
        WriteContext context, string token, U9BomWriteCommand command, U9BomQueryResult initial,
        U9BomWritePreview preview, string actor, CancellationToken cancellationToken)
    {
        var verified = initial;
        U9BusinessBatchResult? result = null;
        var completed = 0;
        try
        {
            // U9C may collapse same-material rows within one Modify request. Submit one explicit item at a time.
            foreach (var component in command.Components)
            {
                var current = await QueryAsync(context, command.ItemCode, command.BomVersionCode, cancellationToken);
                if (!string.Equals(Fingerprint(current), Fingerprint(verified), StringComparison.OrdinalIgnoreCase))
                    throw new PdmRuleException("逐项同步期间U9C BOM被其他客户端修改，已停止后续步骤。");
                var step = command with { Components = [component] };
                var payload = BuildPayload(context.OrganizationCode, step, current);
                await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
                    "u9.bom.step-request", nameof(U9BomReference), $"{command.ItemCode}/{command.BomVersionCode}",
                    JsonSerializer.Serialize(new { preview.RequestSha256, Step = completed + 1, component.Sequence, Request = payload })), cancellationToken);
                result = await writeClient.PostBatchAsync(context.BaseUrl, preview.Path, token, payload, cancellationToken);
                await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
                    "u9.bom.step-response", nameof(U9BomReference), $"{command.ItemCode}/{command.BomVersionCode}",
                    JsonSerializer.Serialize(new { preview.RequestSha256, Step = completed + 1, Result = result })), cancellationToken);
                EnsureWriteSucceeded(result, "逐项写入");
                var actual = await QueryAsync(context, command.ItemCode, command.BomVersionCode, cancellationToken);
                await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
                    "u9.bom.step-readback", nameof(U9BomReference), $"{command.ItemCode}/{command.BomVersionCode}",
                    JsonSerializer.Serialize(new { preview.RequestSha256, Step = completed + 1, Actual = actual })), cancellationToken);
                VerifyResult(step, current, actual);
                verified = actual;
                completed++;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new PdmRuleException($"U9C逐项同步停止：已回查通过{completed}/{command.Components.Count}步；失败步骤可能已生效，请核对审计，勿直接重试。原因：{exception.Message}");
        }
        return (result!, verified);
    }

    private U9BomWritePreview BuildPreview(
        WriteContext context,
        U9BomWriteCommand normalized,
        U9BomQueryResult current,
        IReadOnlyList<U9BomQuantityReconciliation> quantityReconciliations)
    {
        var payload = BuildPayload(context.OrganizationCode, normalized, current);
        var baseline = Fingerprint(current);
        var (addedCount, retainedCount) = ComponentDelta(normalized, current);
        return new(
            normalized.Operation,
            PathFor(context, normalized.Operation),
            payload,
            Hash($"{normalized.Operation}\n{baseline}\n{payload}"),
            baseline,
            ConfirmationFor(normalized),
            addedCount,
            retainedCount,
            quantityReconciliations,
            timeProvider.GetUtcNow()) { ComponentChanges = Changes(normalized, current),
                HierarchyEffectiveDate = normalized.InheritEffectiveDateForNewRows ? normalized.EffectiveDate : null };
    }

    private async Task DemandPermissionAsync(string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken))
            throw new UnauthorizedAccessException("当前角色无权维护U9C BOM。");
    }

    private async Task<WriteContext> LoadContextAsync(CancellationToken cancellationToken)
    {
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        if (writeClient.WritesPaused) throw new PdmRuleException(U9RuntimePolicy.PausedMessage);
        if (!configuration.WriteEnabled)
            throw new PdmRuleException("U9C真实写入尚未启用，不能执行BOM创建或追加修改。");
        if (string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext))
            throw new PdmRuleException("请先保存U9C应用密钥，再维护BOM。");
        return new(
            Required(configuration.BaseUrl, "U9C地址"),
            Required(configuration.EnterpriseCode, "U9C企业编码"),
            Required(configuration.OrganizationCode, "U9C组织编码"),
            Required(configuration.UserCode, "U9C用户编码"),
            Required(configuration.ClientId, "U9C应用ID"),
            secretProtector.Unprotect(configuration.ClientSecretCiphertext),
            Required(configuration.BomCreatePath, "BOM创建接口"),
            Required(configuration.BomQueryPath, "BOM查询接口"),
            Required(configuration.BomModifyPath, "BOM修改接口"));
    }

    private Task<U9AuthenticationResult> AuthenticateAsync(WriteContext context, CancellationToken cancellationToken) =>
        queryClient.AuthenticateAsync(new(
            context.BaseUrl, context.EnterpriseCode, context.OrganizationCode,
            context.UserCode, context.ClientId, context.ClientSecret), cancellationToken);

    private async Task<U9BomQueryResult> ReadWriteTargetAsync(WriteContext context, U9BomWriteCommand command,
        CancellationToken ct, string? token = null)
    {
        if (command.Session?.HistoricalCreation is not { } creation)
        {
            // A previous create may have reached U9C despite a missing receipt. Check every version.
            var version = command.Session?.PendingCreate == true ? null : command.BomVersionCode;
            return await QueryAsync(context, command.ItemCode, version, ct, token);
        }
        var request = creation.Request;
        if (!Uri.TryCreate(context.BaseUrl, UriKind.Absolute, out var active)
            || !Uri.TryCreate(request.U9Server, UriKind.Absolute, out var expected)
            || Uri.Compare(active, expected, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) != 0
            || context.EnterpriseCode != request.EnterpriseCode || context.OrganizationCode != request.OrganizationCode)
            throw new U9BomReviewRequiredException("当前 U9C 地址、账套或组织与补建确认不符。");
        token ??= (await AuthenticateAsync(context, ct)).Token;
        var child = await QueryAsync(context, command.ItemCode, null, ct, token);
        if (child.Boms.Count != 0)
            throw new U9BomReviewRequiredException("该电气件料号已存在 BOM 版本，已停止补建。");

        var parent = await QueryAsync(context, request.ProjectMotherCode, "A1", ct, token);
        var header = parent.Boms.Count == 1 ? parent.Boms[0] : null;
        var now = timeProvider.GetUtcNow();
        if (header is not { Status: 2, EffectiveDate: { } effective }
            || header.ItemCode != request.ProjectMotherCode || header.BomVersionCode != "A1"
            || effective > now || header.DisableDate <= now || DateOnly.FromDateTime(effective.DateTime) != request.ParentEffectiveDate)
            throw new U9BomReviewRequiredException("项目主 BOM 缺少唯一已核准的 A1，或其生效日期已变化。");
        var related = header.Components.Where(row => row.IsDelete != true &&
            (row.Sequence == request.ProjectChildSequence || row.ItemCode == command.ItemCode)).ToArray();
        if (related is not [var link] || link.Sequence != request.ProjectChildSequence || link.ItemCode != command.ItemCode
            || link.IsEffective != true || link.EffectiveDate > now || link.DisableDate <= now)
            throw new U9BomReviewRequiredException("项目主 BOM 对该电气件料号的引用与核对结果不一致。");
        return child;
    }

    private async Task<U9BomQueryResult> QueryAsync(
        WriteContext context,
        string itemCode,
        string? versionCode,
        CancellationToken cancellationToken,
        string? token = null)
    {
        token ??= (await AuthenticateAsync(context, cancellationToken)).Token;
        var payload = U9BomQueryService.BuildPayload(context.OrganizationCode, itemCode, versionCode);
        var result = await queryClient.QueryBomsAsync(context.BaseUrl, context.BomQueryPath, token, payload, cancellationToken);
        if (result.ResponseCode != 0)
            throw new PdmRuleException($"U9C BOM前置查询失败（ResCode={result.ResponseCode}）：{result.ResponseMessage ?? "未返回错误说明"}。");
        if (result.Boms.Any(bom => !string.Equals(bom.OrganizationCode?.Trim(), context.OrganizationCode, StringComparison.OrdinalIgnoreCase)))
            throw new U9BomReviewRequiredException("U9C 返回的 BOM 组织缺失或与当前组织不一致，已停止同步，请人工复核。");
        return result;
    }

    private static U9BomWriteCommand WithLedgerBaseline(U9BomWriteCommand command, WriteContext context, U9BomQueryResult current)
    {
        if (command.Session is not { } session) return command;
        session.ValidateRows(current, context.EnterpriseCode, context.OrganizationCode);
        return command with { PreviousApprovedComponents = session.Previous };
    }

    private static U9BomWriteCommand Normalize(U9BomWriteCommand command)
    {
        if (command.Operation == U9BomWriteOperation.Delete)
            throw new PdmRuleException("U9C BOM长期保持A1且已有业务引用，PLM禁止删除整张BOM。");
        var itemCode = Required(command.ItemCode, "母件料号");
        var requestedVersionCode = Required(command.BomVersionCode, "BOM版本");
        if (!string.Equals(requestedVersionCode, "A1", StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("U9C BOM版本固定为A1，不允许创建或修改其他版本。");
        var productUomCode = Required(command.ProductUomCode, "产品计量单位");
        if (command.Lot <= 0) throw new PdmRuleException("生产批量必须大于0。");
        if (command.Components.Count == 0
            && !(command.Operation == U9BomWriteOperation.Create && command.AllowEmptyCreate)
            && !(command.ReconcileComponentTotals && command.PreviousApprovedComponents is not null))
            throw new PdmRuleException("创建或修改BOM时至少需要一条子件。");

        var components = command.Components.Select(component =>
        {
            if (component.Sequence <= 0) throw new PdmRuleException("子件行号必须大于0。");
            if (component.UsageQty <= 0) throw new PdmRuleException($"子件{component.Sequence}的用量必须大于0。");
            if (component.ParentQty <= 0) throw new PdmRuleException($"子件{component.Sequence}的母件底数必须大于0。");
            if (component.IsDelete)
                throw new PdmRuleException("U9C A1采用只追加策略，不能提交删除行。");
            return component with
            {
                ItemCode = Required(component.ItemCode, $"子件{component.Sequence}料号"),
                IssueUomCode = Required(component.IssueUomCode, $"子件{component.Sequence}发料单位"),
                ItemVersionCode = NormalizeText(component.ItemVersionCode),
                Remark = NormalizeText(component.Remark)
            };
        }).ToArray();
        if (components.GroupBy(component => component.Sequence).Any(group => group.Count() > 1))
            throw new PdmRuleException("子件行号不能重复。");

        return command with
        {
            ItemCode = itemCode,
            BomVersionCode = "A1",
            ProductUomCode = productUomCode,
            Components = components,
            ProjectMapNum = NormalizeText(command.ProjectMapNum),
            Explain = NormalizeText(command.Explain)
        };
    }

    private static ReconciledCommand ReconcileComponentTotals(U9BomWriteCommand command, U9BomQueryResult current)
    {
        if (!command.ReconcileComponentTotals) return new(command, []);
        static string Key(string itemCode, string? unitCode, decimal parentQty) =>
            $"{itemCode.Trim()}|{unitCode?.Trim()}|{parentQty.ToString("G29", CultureInfo.InvariantCulture)}";
        var desired = command.Components
            .GroupBy(component => Key(component.ItemCode, component.IssueUomCode, component.ParentQty), StringComparer.OrdinalIgnoreCase)
            .Select(group => (Key: group.Key, Template: group.First(), Total: group.Sum(component => component.UsageQty)))
            .ToList();
        if (command.Operation != U9BomWriteOperation.Modify)
            return new(command, desired.Select(item => new U9BomQuantityReconciliation(
                item.Template.ItemCode, item.Template.IssueUomCode, item.Template.ParentQty,
                item.Total, 0, item.Total)).ToArray());

        var allExisting = FindMatching(current, command)?.Components
            .Where(component => component.IsDelete != true)
            .ToArray() ?? [];
        if (allExisting.Any(component => component.Sequence is null))
            throw new PdmRuleException("U9C BOM返回了缺少项次的历史子件，不能安全计算追加数量，请人工复核。");
        if (allExisting.GroupBy(component => component.Sequence).Any(group => group.Count() > 1))
            throw new PdmRuleException("U9C BOM历史子件项次重复，不能安全定位修改或删除行，请人工复核。");
        var managed = (command.PreviousApprovedComponents ?? []).Select(component => component.Sequence).ToHashSet();
        var existing = command.PreserveHistoricalHeader
            ? allExisting.Where(component => managed.Contains(component.Sequence!.Value)).ToArray() : allExisting;
        var existingByCode = existing.ToLookup(component => component.ItemCode?.Trim(), StringComparer.OrdinalIgnoreCase);
        var desiredKeys = desired.Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var previous in command.PreviousApprovedComponents ?? [])
        {
            var key = Key(previous.ItemCode, previous.IssueUomCode, previous.ParentQty);
            if (desiredKeys.Add(key))
                desired.Add((key, previous, 0));
        }
        foreach (var item in desired)
        {
            var related = existingByCode[item.Template.ItemCode.Trim()];
            if (related.Any(component => !component.UsageQty.HasValue
                || !component.ParentQty.HasValue
                || string.IsNullOrWhiteSpace(component.IssueUomCode)))
                throw new PdmRuleException($"U9C BOM中子件{item.Template.ItemCode}的数量、发料单位或母件底数不完整，不能安全计算追加数量，请人工复核。");
            if (related.Any(component => !string.Equals(
                Key(component.ItemCode!, component.IssueUomCode, component.ParentQty!.Value), item.Key,
                StringComparison.OrdinalIgnoreCase)))
                throw new PdmRuleException($"U9C BOM中子件{item.Template.ItemCode}存在不同发料单位或母件底数，不能自动合并数量，请人工复核。");
        }
        var existingTotals = existing
            .Where(component => !string.IsNullOrWhiteSpace(component.ItemCode) && component.UsageQty.HasValue && component.ParentQty.HasValue)
            .GroupBy(component => Key(component.ItemCode!, component.IssueUomCode, component.ParentQty!.Value), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(component => component.UsageQty!.Value), StringComparer.OrdinalIgnoreCase);
        var nextSequence = allExisting.Select(component => component.Sequence!.Value).DefaultIfEmpty(0).Max();
        var additions = new List<U9BomComponentCommand>();
        var quantities = new List<U9BomQuantityReconciliation>();
        var previousTotals = (command.PreviousApprovedComponents ?? [])
            .GroupBy(component => Key(component.ItemCode, component.IssueUomCode, component.ParentQty), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(component => component.UsageQty), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, template, total) in desired)
        {
            var existingTotal = existingTotals.GetValueOrDefault(key);
            if (existingTotal > total)
            {
                if (!previousTotals.TryGetValue(key, out var previousTotal) || previousTotal != existingTotal)
                    throw new PdmRuleException($"U9C BOM中子件{template.ItemCode}现有总用量{FormatQuantity(existingTotal)}大于PLM审核总量{FormatQuantity(total)}；与已核实的管理行不一致或缺少归属依据，不能安全减量/删除，请人工复核。");
                var remaining = existingTotal - total;
                foreach (var row in existingByCode[template.ItemCode.Trim()].OrderByDescending(component => component.Sequence))
                {
                    if (row.UsageQty is null or <= 0 || row.ParentQty != template.ParentQty
                        || !string.Equals(row.IssueUomCode, template.IssueUomCode, StringComparison.OrdinalIgnoreCase))
                        throw new PdmRuleException($"子件{template.ItemCode}历史行数量或单位不完整，不能安全减量/删除。");
                    if (remaining <= 0) break;
                    var reduction = Math.Min(row.UsageQty.Value, remaining);
                    additions.Add(template with { Sequence = row.Sequence!.Value, UsageQty = row.UsageQty.Value - reduction,
                        IsDelete = reduction == row.UsageQty.Value });
                    remaining -= reduction;
                }
                quantities.Add(new(template.ItemCode, template.IssueUomCode, template.ParentQty, total, existingTotal, total - existingTotal));
                continue;
            }
            var delta = total - existingTotal;
            quantities.Add(new(template.ItemCode, template.IssueUomCode, template.ParentQty, total, existingTotal, delta));
            if (delta <= 0) continue;
            nextSequence = ((nextSequence / 10) + 1) * 10;
            additions.Add(template with { Sequence = nextSequence, UsageQty = delta });
        }
        return new(command with { Components = additions }, quantities);
    }

    private static string FormatQuantity(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);

    private static void ValidateCurrent(U9BomWriteCommand command, U9BomQueryResult current)
    {
        var matching = FindMatching(current, command);
        if (command.Operation == U9BomWriteOperation.Create)
        {
            if (command.PreserveHistoricalHeader) throw new U9BomReviewRequiredException("未找到已关联的历史 A1，不能自动新建，请复核。");
            if (matching is not null) throw new PdmRuleException("U9C中已存在相同母件和版本的BOM，不能重复创建。");
            return;
        }

        if (matching is null) throw new PdmRuleException("U9C中未找到要修改的A1 BOM。");
        if (command.PreserveHistoricalHeader && (matching.Lot != command.Lot
            || !U9UnitCatalog.TryNormalizeBomUnit(matching.ProductUomCode, out var oldUnit)
            || oldUnit != U9UnitCatalog.NormalizeBomUnit(command.ProductUomCode)))
            throw new U9BomReviewRequiredException("历史 A1 的母件批量或计量单位与本次发布口径不一致，请先复核。");
        if (!command.PreserveHistoricalHeader && !IsPdmOwned(matching, command))
            throw new PdmRuleException("该BOM不是由PLM受控创建，当前仅允许查询，不能修改。");
        ValidateAppendOnlyModification(command, matching);
    }

    private static void EnsureWriteSucceeded(U9BusinessBatchResult result, string action)
    {
        if (result.ResponseCode != 0)
            throw new PdmRuleException($"U9C BOM{action}失败（ResCode={result.ResponseCode}）：{result.ResponseMessage ?? "未返回错误说明"}。");
        var row = result.Rows.SingleOrDefault()
            ?? throw new PdmRuleException($"U9C BOM{action}未返回逐条处理结果，无法确认成功。");
        if (!row.IsSuccess)
            throw new PdmRuleException($"U9C BOM{action}失败：{row.ErrorMessage ?? "未返回错误说明"}。");
    }

    internal static void VerifyResult(U9BomWriteCommand command, U9BomQueryResult beforeWrite, U9BomQueryResult verification)
    {
        var matching = FindMatching(verification, command);
        if (matching is null) throw new PdmRuleException("U9C已返回写入成功，但自动回查未找到该BOM版本。");
        var previousHeader = FindMatching(beforeWrite, command);
        if (command.PreserveHistoricalHeader && (previousHeader is null
            || !Equals(previousHeader with { Components = Array.Empty<U9BomComponentReference>() },
                       matching with { Components = Array.Empty<U9BomComponentReference>() })))
            throw new U9BomReviewRequiredException("U9C 回查发现历史 BOM 表头发生变化，已暂停同步，请人工复核。");
        if (!command.PreserveHistoricalHeader && !IsPdmOwned(matching, command))
            throw new PdmRuleException("U9C自动回查的BOM缺少PLM来源标识。");
        if (command.InheritEffectiveDateForNewRows && command.Operation == U9BomWriteOperation.Create
            && matching.EffectiveDate?.Date != command.EffectiveDate?.ToDateTime(TimeOnly.MinValue))
            throw new PdmRuleException("U9C回查发现BOM生效日期与已确认的写入日期不一致，不能确认同步成功，请核对后重试。");

        var expected = command.Components.OrderBy(component => component.Sequence).ToArray();
        var actual = matching.Components.Where(component => component.IsDelete != true).OrderBy(component => component.Sequence).ToArray();
        var baseline = previousHeader?.Components.Where(component => component.IsDelete != true).ToArray() ?? [];
        var actualBySequence = actual.ToLookup(row => row.Sequence);
        var baselineBySequence = baseline.ToLookup(row => row.Sequence);
        if (command.InheritEffectiveDateForNewRows && expected.Where(component => !component.IsDelete
            && !baselineBySequence.Contains(component.Sequence)).Any(component =>
            !actualBySequence[component.Sequence].Any(row => SameEffectiveDate(component, row))))
            throw new PdmRuleException("U9C回查发现子件生效日期与已确认的写入日期不一致，不能确认同步成功，请核对后重试。");
        if (command.Operation == U9BomWriteOperation.Create)
        {
            if (expected.Length == actual.Length && expected.All(component =>
                    actualBySequence[component.Sequence].Any(reference => SameCore(component, reference) && RequiredCreationFlags(reference, matching)))) return;
            throw new PdmRuleException(
                $"U9C自动回查的BOM子件与PLM提交内容不一致：期望{DescribeComponents(expected)}；实际{DescribeComponents(actual)}。");
        }

        var changedSequences = expected.Select(component => component.Sequence).ToHashSet();
        if (baseline.Where(component => !changedSequences.Contains(component.Sequence ?? 0)).Any(component =>
            !actualBySequence[component.Sequence].Any(reference => SameCore(component, reference) && SameAttributes(component, reference))))
            throw new PdmRuleException("U9C修改后回查发现非本次变更的历史子件被删除或变更，已停止确认本次同步成功。");
        foreach (var component in expected)
        {
            var actualRows = actualBySequence[component.Sequence];
            if (component.IsDelete ? actualRows.Any() : !actualRows.Any(reference => SameCore(component, reference)))
                throw new PdmRuleException($"U9C修改后回查不一致：子件{component.Sequence}/{component.ItemCode}应{(component.IsDelete ? "删除" : $"为数量{FormatQuantity(component.UsageQty)}")}，请人工复核；请勿盲目重试。");
            var previous = baselineBySequence[component.Sequence].FirstOrDefault();
            if (!component.IsDelete && previous is not null && !actualRows.Any(row => SameCore(component, row) && SameAttributes(previous, row)))
                throw new PdmRuleException($"U9C修改后子件{component.Sequence}/{component.ItemCode}的有效状态、日期或其他属性发生非预期变化，请人工复核。");
        }
        var additions = expected.Where(component => !component.IsDelete && !baselineBySequence.Contains(component.Sequence)).ToArray();
        if (additions.Any(component => !actualBySequence[component.Sequence].Any(reference => SameCore(component, reference) && RequiredCreationFlags(reference, matching))))
            throw new PdmRuleException($"U9C追加修改后回查缺少新增子件：{DescribeComponents(additions)}。");
        if (actual.Length != baseline.Length + additions.Length - expected.Count(component => component.IsDelete))
            throw new PdmRuleException("U9C回查子件行数与预期不一致，请人工复核。");
    }

    private static bool RequiredCreationFlags(U9BomComponentReference component, U9BomReference bom) =>
        component.UsageQtyType == 1 && component.IsSpecialUseItem == true && component.IsIssueOrgFixed == true
        && component.IsCharge == true && string.Equals(component.CostElementCode, "No101", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(component.IssueOrgCode)
        && string.Equals(component.IssueOrgCode, bom.OrganizationCode, StringComparison.OrdinalIgnoreCase);

    private static U9BomReference? FindMatching(U9BomQueryResult result, U9BomWriteCommand command)
    {
        var matches = result.Boms.Where(bom =>
            string.Equals(bom.ItemCode, command.ItemCode, StringComparison.OrdinalIgnoreCase)
            && string.Equals(bom.BomVersionCode, command.BomVersionCode, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1) throw new PdmRuleException("U9C返回多张相同母件和版本的BOM，不能安全定位，请人工复核。");
        return matches.FirstOrDefault();
    }

    private static void ValidateAppendOnlyModification(U9BomWriteCommand command, U9BomReference current)
    {
        var currentBySequence = current.Components
            .Where(component => component.IsDelete != true && component.Sequence is not null)
            .ToDictionary(component => component.Sequence!.Value);
        foreach (var component in command.Components)
        {
            if (!currentBySequence.TryGetValue(component.Sequence, out var existing)) continue;
            if (command.PreviousApprovedComponents is not null && command.ReconcileComponentTotals
                && string.Equals(component.ItemCode, existing.ItemCode, StringComparison.OrdinalIgnoreCase)
                && component.ParentQty == existing.ParentQty
                && string.Equals(component.IssueUomCode, existing.IssueUomCode, StringComparison.OrdinalIgnoreCase)) continue;
            if (!SameCore(component, existing))
                throw new PdmRuleException($"U9C A1的原有项次{component.Sequence}不能修改料号、用量、单位或母件底数；请保留原行并新增项次。");
        }
    }

    private static (int Added, int Retained) ComponentDelta(U9BomWriteCommand command, U9BomQueryResult current)
    {
        if (command.Operation == U9BomWriteOperation.Create) return (command.Components.Count, 0);
        var existing = FindMatching(current, command)?.Components
            .Where(component => component.IsDelete != true && component.Sequence is not null)
            .ToArray() ?? [];
        var existingSequences = existing.Select(component => component.Sequence!.Value).ToHashSet();
        var requestedSequences = command.Components.Select(component => component.Sequence).ToHashSet();
        return (
            command.Components.Count(component => !existingSequences.Contains(component.Sequence)),
            existing.Count(component => !requestedSequences.Contains(component.Sequence!.Value)));
    }

    private static bool SameCore(U9BomComponentCommand expected, U9BomComponentReference actual) =>
        expected.Sequence == actual.Sequence
        && string.Equals(expected.ItemCode, actual.ItemCode, StringComparison.OrdinalIgnoreCase)
        && expected.UsageQty == actual.UsageQty
        && expected.ParentQty == actual.ParentQty
        && string.Equals(expected.IssueUomCode, actual.IssueUomCode, StringComparison.OrdinalIgnoreCase);

    private static bool SameEffectiveDate(U9BomComponentCommand expected, U9BomComponentReference actual) =>
        expected.EffectiveDate?.ToDateTime(TimeOnly.MinValue) == actual.EffectiveDate?.Date;

    internal static bool SameCore(U9BomComponentReference expected, U9BomComponentReference actual) =>
        expected.Sequence == actual.Sequence
        && string.Equals(expected.ItemCode, actual.ItemCode, StringComparison.OrdinalIgnoreCase)
        && expected.UsageQty == actual.UsageQty
        && expected.ParentQty == actual.ParentQty
        && string.Equals(expected.IssueUomCode, actual.IssueUomCode, StringComparison.OrdinalIgnoreCase);

    internal static bool SameAttributes(U9BomComponentReference expected, U9BomComponentReference actual) =>
        expected.IsEffective == actual.IsEffective
        && (expected.OperationNum ?? "") == (actual.OperationNum ?? "")
        && expected.ComponentType == actual.ComponentType
        && expected.EffectiveDate?.Date == actual.EffectiveDate?.Date
        && expected.DisableDate?.Date == actual.DisableDate?.Date
        && (expected.ItemVersionCode ?? "") == (actual.ItemVersionCode ?? "")
        && (expected.Remark ?? "") == (actual.Remark ?? "")
        && (expected.ProjectMapNum ?? "") == (actual.ProjectMapNum ?? "")
        && expected.IssueStyle == actual.IssueStyle
        && expected.SupplyStyle == actual.SupplyStyle
        && expected.IsPhantomPart == actual.IsPhantomPart
        && expected.UsageQtyType == actual.UsageQtyType
        && expected.IsSpecialUseItem == actual.IsSpecialUseItem
        && expected.IsIssueOrgFixed == actual.IsIssueOrgFixed
        && expected.IsCharge == actual.IsCharge
        && string.Equals(expected.CostElementCode, actual.CostElementCode, StringComparison.OrdinalIgnoreCase)
        && string.Equals(expected.IssueOrgCode, actual.IssueOrgCode, StringComparison.OrdinalIgnoreCase);

    private static string DescribeComponents(IEnumerable<U9BomComponentCommand> components) =>
        string.Join(",", components.Select(component =>
            $"{component.Sequence}/{component.ItemCode}/{component.UsageQty.ToString(CultureInfo.InvariantCulture)}/{component.IssueUomCode}/{component.ParentQty.ToString(CultureInfo.InvariantCulture)}"));

    private static string DescribeComponents(IEnumerable<U9BomComponentReference> components) =>
        string.Join(",", components.Select(component =>
            $"{component.Sequence}/{component.ItemCode}/{component.UsageQty?.ToString(CultureInfo.InvariantCulture)}/{component.IssueUomCode}/{component.ParentQty?.ToString(CultureInfo.InvariantCulture)}"));

    private static string BuildPayload(
        string organizationCode,
        U9BomWriteCommand command,
        U9BomQueryResult current)
    {
        var row = new Dictionary<string, object?>
        {
            ["BOMComponents"] = BuildComponents(command, current, organizationCode),
            ["ItemMaster"] = Archive(command.ItemCode),
            ["BOMVersionCode"] = command.BomVersionCode,
            ["AlternateType"] = 0,
            ["Lot"] = command.Lot,
            ["ProductUOM"] = Archive(command.ProductUomCode),
            ["EffectiveDate"] = FormatDate(command.EffectiveDate ?? DefaultEffectiveDate),
            ["DisableDate"] = FormatDate(command.DisableDate ?? DateOnly.MaxValue),
            ["FromQty"] = 0,
            ["ToQty"] = 0,
            ["IsPrimaryLot"] = true,
            ["Status"] = 0,
            ["Org"] = Archive(organizationCode),
            ["BOMSort"] = command.BomSort,
            ["ProjectMapNum"] = command.ProjectMapNum ?? string.Empty,
            ["Explain"] = AddOwnershipStamp(command.Explain, command.ItemCode, command.BomVersionCode),
            ["BOMType"] = command.BomType,
            ["OtherID"] = OwnershipMarker(command.ItemCode, command.BomVersionCode),
            ["IsCostRoll"] = false,
            ["ItemSource"] = 0
        };
        if (command.Operation == U9BomWriteOperation.Modify)
        {
            var existing = FindMatching(current, command)!;
            row["Status"] = existing.Status ?? throw new PdmRuleException("U9C BOM缺少审核状态，不能安全修改。");
            row["EffectiveDate"] = existing.EffectiveDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? row["EffectiveDate"];
            row["DisableDate"] = existing.DisableDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? row["DisableDate"];
            if (command.PreserveHistoricalHeader)
            {
                row["Explain"] = existing.Explain ?? string.Empty;
                row["OtherID"] = existing.OtherId ?? string.Empty;
                row["Lot"] = existing.Lot ?? throw new U9BomReviewRequiredException("历史 A1 缺少母件批量，请复核。");
                row["ProductUOM"] = Archive(Required(existing.ProductUomCode, "历史 A1 产品计量单位"));
                row["AlternateType"] = existing.AlternateType ?? row["AlternateType"];
                row["BOMSort"] = existing.BomSort ?? row["BOMSort"];
                row["BOMType"] = existing.BomType ?? row["BOMType"];
                row["ProjectMapNum"] = existing.ProjectMapNum ?? string.Empty;
                row["IsCostRoll"] = existing.IsCostRoll ?? row["IsCostRoll"];
                row["ItemSource"] = existing.ItemSource ?? row["ItemSource"];
                row["BOMMasterChangeDTOList"] = Array.Empty<Dictionary<string, string>>();
            }
            else
                row["BOMMasterChangeDTOList"] = new[] { Change("Explain", AddOwnershipStamp(command.Explain, command.ItemCode, command.BomVersionCode)) };
        }
        return JsonSerializer.Serialize(new[] { row });
    }

    private static IReadOnlyList<Dictionary<string, object?>> BuildComponents(
        U9BomWriteCommand command,
        U9BomQueryResult current, string organizationCode)
    {
        if (command.Operation == U9BomWriteOperation.Create)
            return command.Components.Select(component => BuildComponent(component, organizationCode)).ToArray();
        var existingSequences = FindMatching(current, command)?.Components
            .Where(component => component.IsDelete != true && component.Sequence is not null)
            .Select(component => component.Sequence!.Value)
            .ToHashSet() ?? [];
        return command.Components.Where(component => !existingSequences.Contains(component.Sequence)
            || component.IsDelete || !FindMatching(current, command)!.Components.Any(row => SameCore(component, row))).Select(component =>
        {
            if (!existingSequences.Contains(component.Sequence)) return BuildComponent(component, organizationCode);
            var previous = FindMatching(current, command)!.Components.Single(row => row.Sequence == component.Sequence && row.IsDelete != true);
            var row = BuildComponent(component with
            {
                UsageQty = component.IsDelete ? previous.UsageQty ?? throw new PdmRuleException("待删除子件缺少原数量。") : component.UsageQty,
                IsEffective = previous.IsEffective ?? throw new PdmRuleException($"子件{component.Sequence}缺少有效状态，不能安全修改。"),
                ItemVersionCode = previous.ItemVersionCode,
                // Historical row dates are preserved; only newly created rows inherit the root BOM date.
                EffectiveDate = previous.EffectiveDate is { } effective ? DateOnly.FromDateTime(effective.DateTime) : component.EffectiveDate,
                DisableDate = previous.DisableDate is { } disable ? DateOnly.FromDateTime(disable.DateTime) : component.DisableDate,
                Remark = previous.Remark,
                ComponentType = previous.ComponentType ?? component.ComponentType,
                IssueStyle = previous.IssueStyle ?? component.IssueStyle,
                SupplyStyle = previous.SupplyStyle ?? component.SupplyStyle,
                IsPhantomPart = previous.IsPhantomPart ?? component.IsPhantomPart
            }, organizationCode);
            row["ProjectMapNum"] = previous.ProjectMapNum ?? string.Empty;
            if (previous.OperationNum is not null) row["OperationNum"] = previous.OperationNum;
            // Existing rows are not a historical-data migration; preserve their original usage type.
            row["UsageQtyType"] = previous.UsageQtyType
                ?? throw new PdmRuleException($"子件{component.Sequence}缺少用量类型，不能安全修改。");
            row["IsSpecialUseItem"] = previous.IsSpecialUseItem
                ?? throw new PdmRuleException($"子件{component.Sequence}缺少专项控制状态，不能安全修改。");
            row["IsIssueOrgFixed"] = previous.IsIssueOrgFixed
                ?? throw new PdmRuleException($"子件{component.Sequence}缺少特定供应组织状态，不能安全修改。");
            if (string.IsNullOrWhiteSpace(previous.IssueOrgCode)) row.Remove("IssueOrg");
            else row["IssueOrg"] = Archive(previous.IssueOrgCode);
            // Quantity changes/deletions must not migrate historical cost settings.
            if (previous.IsCharge is { } isCharge) row["IsCharge"] = isCharge;
            else row.Remove("IsCharge");
            if (string.IsNullOrWhiteSpace(previous.CostElementCode)) row.Remove("CostElement");
            else row["CostElement"] = Archive(previous.CostElementCode);
            if (!component.IsDelete)
            {
                var changes = new List<Dictionary<string, string>> { Change("UsageQty", FormatQuantity(component.UsageQty)) };
                row["BOMComponentChangeDTOList"] = changes;
            }
            return row;
        }).ToArray();
    }

    private static IReadOnlyList<U9BomComponentChange> Changes(U9BomWriteCommand command, U9BomQueryResult current)
    {
        var existing = FindMatching(current, command)?.Components ?? [];
        return command.Components.Where(component => component.IsDelete || !existing.Any(row => row.IsDelete != true && SameCore(component, row))).Select(component =>
        {
            var previous = existing.FirstOrDefault(row => row.Sequence == component.Sequence && row.IsDelete != true);
            return new U9BomComponentChange(component.Sequence, component.ItemCode,
                component.IsDelete ? "删除" : previous is null ? "新增" : "修改", previous?.UsageQty ?? 0, component.IsDelete ? 0 : component.UsageQty);
        }).ToArray();
    }

    private static Dictionary<string, object?> BuildComponent(U9BomComponentCommand component, string organizationCode) => new()
        {
            ["Sequence"] = component.Sequence,
            ["ItemMaster"] = Archive(component.ItemCode),
            ["ComponentType"] = component.ComponentType,
            ["ItemVersionCode"] = component.ItemVersionCode ?? string.Empty,
            ["IsEffective"] = component.IsEffective,
            ["EffectiveDate"] = FormatDate(component.EffectiveDate ?? DefaultEffectiveDate),
            ["DisableDate"] = FormatDate(component.DisableDate ?? DateOnly.MaxValue),
            ["Remark"] = component.Remark ?? string.Empty,
            ["IssueStyle"] = component.IssueStyle,
            ["SupplyStyle"] = component.SupplyStyle,
            ["IsPhantomPart"] = component.IsPhantomPart,
            ["UsageQtyType"] = 1,
            ["IsSpecialUseItem"] = true,
            ["IsIssueOrgFixed"] = true,
            ["IssueOrg"] = Archive(organizationCode),
            ["IsCharge"] = true,
            // Organization 7's active material-cost archive, verified by code (not database ID).
            ["CostElement"] = Archive("No101"),
            ["UsageQty"] = component.UsageQty,
            ["IssueUOM"] = Archive(component.IssueUomCode),
            ["ParentQty"] = component.ParentQty,
            ["IsDelete"] = component.IsDelete
        };

    private static Dictionary<string, string> Change(string property, string value) => new()
    {
        ["PropName"] = property,
        ["PropValue"] = value
    };

    internal static string Fingerprint(U9BomQueryResult result)
    {
        var normalized = result.Boms
            .OrderBy(bom => bom.ItemCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(bom => bom.BomVersionCode, StringComparer.OrdinalIgnoreCase)
            .Select(bom => new
            {
                bom.ItemCode,
                bom.BomVersionCode,
                bom.OrganizationCode,
                bom.OtherId,
                bom.Lot,
                bom.ProductUomCode,
                bom.EffectiveDate,
                bom.DisableDate,
                bom.Status,
                bom.ProjectMapNum,
                bom.Explain,
                Components = bom.Components.OrderBy(component => component.Sequence).Select(component => new
                {
                    component.Sequence,
                    component.OperationNum,
                    component.ItemCode,
                    component.UsageQty,
                    component.UsageQtyType,
                    component.IsSpecialUseItem,
                    component.IsIssueOrgFixed,
                    component.IssueOrgCode,
                    component.IsCharge,
                    component.CostElementCode,
                    component.IssueUomCode,
                    component.ParentQty,
                    component.IsEffective,
                    component.EffectiveDate,
                    component.DisableDate,
                    component.ItemVersionCode,
                    component.Remark,
                    component.ProjectMapNum,
                    component.ComponentType,
                    component.IssueStyle,
                    component.SupplyStyle,
                    component.IsPhantomPart,
                    component.IsDelete
                })
            });
        return Hash(JsonSerializer.Serialize(normalized));
    }

    private static string OwnershipMarker(string itemCode, string versionCode) =>
        $"pdm-bom-{Hash($"{itemCode.Trim().ToUpperInvariant()}|{versionCode.Trim().ToUpperInvariant()}")[..24].ToLowerInvariant()}";

    private static string OwnershipStamp(string itemCode, string versionCode) =>
        $"[PDM:{OwnershipMarker(itemCode, versionCode)}]";

    private static string AddOwnershipStamp(string? explain, string itemCode, string versionCode)
    {
        var stamp = OwnershipStamp(itemCode, versionCode);
        if (explain?.Contains(stamp, StringComparison.OrdinalIgnoreCase) == true) return explain.Trim();
        return string.IsNullOrWhiteSpace(explain) ? stamp : $"{stamp} {explain.Trim()}";
    }

    private static bool IsPdmOwned(U9BomReference bom, U9BomWriteCommand command)
    {
        var marker = OwnershipMarker(command.ItemCode, command.BomVersionCode);
        if (string.Equals(bom.OtherId, marker, StringComparison.OrdinalIgnoreCase)) return true;
        return bom.Explain?.Contains(OwnershipStamp(command.ItemCode, command.BomVersionCode), StringComparison.OrdinalIgnoreCase) == true;
    }

    private static string ConfirmationFor(U9BomWriteCommand command) =>
        $"{OperationName(command.Operation)} {command.ItemCode}/{command.BomVersionCode}";

    private static string OperationName(U9BomWriteOperation operation) => operation switch
    {
        U9BomWriteOperation.Create => "创建",
        U9BomWriteOperation.Modify => "修改",
        U9BomWriteOperation.Delete => throw new PdmRuleException("PLM禁止删除U9C A1 BOM。"),
        _ => throw new PdmRuleException("不支持的BOM写入操作。")
    };

    private static string PathFor(WriteContext context, U9BomWriteOperation operation) => operation switch
    {
        U9BomWriteOperation.Create => context.BomCreatePath,
        U9BomWriteOperation.Modify => context.BomModifyPath,
        U9BomWriteOperation.Delete => throw new PdmRuleException("PLM禁止删除U9C A1 BOM。"),
        _ => throw new PdmRuleException("不支持的BOM写入操作。")
    };

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static Dictionary<string, string> Archive(string code) => new() { ["Code"] = code };
    private static string FormatDate(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Required(string? value, string field) => NormalizeText(value) ?? throw new PdmRuleException($"{field}不能为空。");
    private static string? NormalizeText(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string TargetFingerprint(WriteContext context) => Hash(JsonSerializer.Serialize(new
    {
        context.BaseUrl, context.EnterpriseCode, context.OrganizationCode, context.ClientId,
        context.UserCode, context.BomQueryPath, context.BomCreatePath, context.BomModifyPath
    }));

    private sealed record WriteContext(
        string BaseUrl,
        string EnterpriseCode,
        string OrganizationCode,
        string UserCode,
        string ClientId,
        string ClientSecret,
        string BomCreatePath,
        string BomQueryPath,
        string BomModifyPath);
}
