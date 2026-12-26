using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

internal sealed class U9MaterialExecutionSession(
    U9MaterialIntegrationConfiguration configuration,
    string token)
{
    public U9MaterialIntegrationConfiguration Configuration { get; } = configuration;
    public string Token { get; private set; } = token;
    public HashSet<string> ValidatedUnitCodes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void UpdateToken(string refreshedToken) => Token = refreshedToken;
}

public sealed class U9MaterialIntegrationService(
    IMaterialRepository materials,
    IPdmRepository repository,
    IU9SecretProtector secretProtector,
    IU9OpenApiClient client,
    TimeProvider timeProvider,
    HistoricalBomProtectionService? historyProtection = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HashSet<string> SampleCategoryCodes = new(StringComparer.OrdinalIgnoreCase) { "0101", "0102", "0204" };
    private const int ExpiredU9TokenResponseCode = 402;

    public async Task<U9ConnectionTestResult> TestConnectionAsync(
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken))
            throw new UnauthorizedAccessException("当前角色无权测试U9C连接。");

        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext))
            throw new PdmRuleException("请先保存U9C应用密钥，再测试认证。");

        var request = new U9AuthenticationRequest(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            secretProtector.Unprotect(configuration.ClientSecretCiphertext));
        await client.AuthenticateAsync(request, cancellationToken);

        var testedAt = timeProvider.GetUtcNow();
        await repository.AppendAuditAsync(new AuditEntry(
            Guid.NewGuid(),
            testedAt,
            actor,
            "u9.material-integration.authenticate",
            nameof(U9MaterialIntegrationConfiguration),
            "u9-material",
            $"U9C OAuth2认证测试成功：{configuration.BaseUrl}；企业：{configuration.EnterpriseCode}；组织：{configuration.OrganizationCode}；应用：{configuration.ClientId}"), cancellationToken);

        return new U9ConnectionTestResult(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            testedAt);
    }

    public async Task<U9ItemQueryResult> QueryByCodeAsync(
        string materialCode,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialView, cancellationToken))
            throw new UnauthorizedAccessException("当前角色无权查询U9C料品。");
        var code = materialCode.Trim();
        if (string.IsNullOrWhiteSpace(code)) throw new PdmRuleException("物料编码不能为空。");
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        if (!string.Equals(configuration.ItemQueryPath, U9MaterialContract.QueryPath, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("U9C料品Query路径与已冻结的官方合同不一致。");
        if (string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext)) throw new PdmRuleException("U9C应用密钥尚未配置。");
        var authentication = await client.AuthenticateAsync(new(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            secretProtector.Unprotect(configuration.ClientSecretCiphertext)), cancellationToken);
        var result = await client.QueryItemsAsync(
            configuration.BaseUrl,
            configuration.ItemQueryPath,
            authentication.Token,
            U9MaterialPayloadFactory.QueryPayload(code, $"pdm-query-{Guid.NewGuid():N}"),
                        cancellationToken);
        await repository.AppendAuditAsync(new AuditEntry(
            Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "u9.material.query", nameof(PdmMaterial), code,
            $"按编码只读查询U9C料品：{code}；结果：{result.Items.Count}条"), cancellationToken);
        return result;
    }

    public async Task<U9MaterialSamplePreview> PreviewSampleAsync(
        IReadOnlyList<string>? categoryCodes,
        int limitPerCategory,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken))
            throw new UnauthorizedAccessException("当前角色无权读取U9C料品样本。");
        var categoriesToQuery = NormalizeSampleCategories(categoryCodes);
        if (limitPerCategory is < 1 or > 10) throw new PdmRuleException("每个分类最多只能同步10个料品。");

        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext))
            throw new PdmRuleException("请先保存U9C应用密钥，再读取料品样本。");
        var authentication = await client.AuthenticateAsync(new(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            secretProtector.Unprotect(configuration.ClientSecretCiphertext)), cancellationToken);

        var items = new List<U9MaterialSampleItem>(categoriesToQuery.Count * limitPerCategory);
        foreach (var categoryCode in categoriesToQuery)
        {
            var category = await materials.FindCategoryAsync(categoryCode, cancellationToken)
                ?? throw new PdmRuleException($"PLM中尚未维护U9C分类 {categoryCode}。");
            if (category.PdmKind is null) throw new PdmRuleException($"分类 {categoryCode} 尚未配置PLM业务类型。");
            var filter = $"MainItemCategory.Code = '{categoryCode}'";
            var referencePayload = JsonSerializer.Serialize(new
            {
                ReferenceCode = "ItemMaster",
                ReferenceEntityFullName = "UFIDA.U9.CBO.SCM.Item.ItemMaster",
                ReferenceDefaultFilter = filter,
                Transclude = string.Empty,
                TargetOrgCode = configuration.OrganizationCode,
                PageIndex = 0,
                PageSize = limitPerCategory,
                Filter = string.Empty,
                FilterObjectXML = string.Empty
            });
            var references = await client.QueryCustomerReferencesAsync(
                configuration.BaseUrl,
                configuration.CustomerQueryPath,
                authentication.Token,
                referencePayload,
                cancellationToken);
            if (references.ResponseCode != 0)
                throw new PdmRuleException($"U9C分类 {categoryCode} 料品参照查询失败（ResCode={references.ResponseCode}）：{references.ResponseMessage ?? "未返回错误说明"}。");

            foreach (var reference in references.Customers.Take(limitPerCategory))
            {
                var detail = await client.QueryItemsAsync(
                    configuration.BaseUrl,
                    configuration.ItemQueryPath,
                    authentication.Token,
                    U9MaterialPayloadFactory.QueryPayload(reference.Code, $"pdm-u9-sample-{categoryCode}-{Guid.NewGuid():N}"),
                    cancellationToken);
                if (detail.ResponseCode != 0)
                    throw new PdmRuleException($"U9C料品 {reference.Code} 查询失败（ResCode={detail.ResponseCode}）：{detail.ResponseMessage ?? "未返回错误说明"}。");
                var item = detail.Items.FirstOrDefault(value => string.Equals(value.U9ItemCode, reference.Code, StringComparison.OrdinalIgnoreCase));
                if (item is null) continue;
                if (!string.Equals(item.U9CategoryCode, categoryCode, StringComparison.OrdinalIgnoreCase))
                    throw new PdmRuleException($"U9C参照返回料品 {reference.Code}，但ItemMaster/Query分类为 {item.U9CategoryCode ?? "空"}；为避免错分未导入任何料品。");
                if (string.IsNullOrWhiteSpace(item.U9UnitCode))
                    throw new PdmRuleException($"U9C料品 {reference.Code} 未返回库存计量单位；为避免错误单位未导入任何料品。");

                var existing = await materials.FindMaterialByCodeAsync(reference.Code, cancellationToken);
                var canImport = true;
                var weight = item.U9Weight is > 0 ? item.U9Weight : null;
                items.Add(new U9MaterialSampleItem(
                    item.U9ItemId ?? string.Empty,
                    reference.Code.Trim(),
                    (item.U9ItemName ?? reference.Name).Trim(),
                    category.Code,
                    category.Name,
                    category.PdmKind.Value,
                    ResolveSupplyMode(item.U9ItemFormAttribute, category.DefaultSupplyMode),
                    U9UnitCatalog.NormalizeInbound(item.U9UnitCode),
                    Clean(item.U9Specification),
                    Clean(item.U9Brand),
                    Clean(item.U9Material),
                    Clean(item.U9SurfaceTreatment),
                    Clean(item.U9Description),
                    weight,
                    weight is null ? null : Clean(item.U9WeightUnitCode),
                    Clean(item.U9PurchaseLink),
                    existing is not null,
                    canImport,
                    existing is null ? "导入初始资料后由PLM主控" : "对账并保留PLM资料及启停状态") { IsEffective = U9MaterialContract.EffectiveState(item) });
            }
        }

        return new U9MaterialSamplePreview(categoriesToQuery, limitPerCategory, items, timeProvider.GetUtcNow());
    }

    public async Task<U9MaterialSampleImportResult> ImportSampleAsync(
        IReadOnlyList<string>? categoryCodes,
        int limitPerCategory,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        var preview = await PreviewSampleAsync(categoryCodes, limitPerCategory, actor, role, cancellationToken);
        var importedAt = timeProvider.GetUtcNow();
        var savedMaterials = new List<PdmMaterial>();
        var createdCount = 0;
        var refreshedCount = 0;
        var skippedCount = 0;
        foreach (var item in preview.Items)
        {
            if (!item.CanImport)
            {
                skippedCount++;
                continue;
            }
            var candidate = new PdmMaterial(
                Guid.NewGuid(), item.MaterialCode, item.Name, item.Kind, item.SupplyMode, item.UnitCode,
                item.Specification, item.Material, item.Remark, item.Brand, item.SurfaceTreatment,
                item.Weight, item.WeightUnit, null,
                MaterialApprovalStatus.Approved, actor, importedAt, item.CategoryCode,
                item.U9ItemId, item.MaterialCode, MaterialSyncStatus.Succeeded,
                actor, importedAt, actor, importedAt, 1, item.CategoryCode,
                IsArchived: item.IsEffective == false, U9SyncConfirmed: true, SourceSystem: MaterialDataSource.U9C, MasterOwner: MaterialMasterOwner.Pdm,
                LastU9SyncedAt: importedAt, PurchaseLink: item.PurchaseLink) { U9IsEffective = item.IsEffective };
            var saved = await materials.UpsertU9MaterialAsync(candidate, cancellationToken);
            if (saved.Id == candidate.Id) createdCount++;
            else refreshedCount++;
            savedMaterials.Add(saved);
        }

        await repository.AppendAuditAsync(new AuditEntry(
            Guid.NewGuid(), importedAt, actor, "u9.material.sample-import", nameof(PdmMaterial), string.Join(',', preview.CategoryCodes),
            $"U9C料品样本导入：每类上限{preview.LimitPerCategory}；新建{createdCount}，刷新{refreshedCount}，跳过{skippedCount}；未执行U9C写入。"), cancellationToken);
        return new U9MaterialSampleImportResult(preview, createdCount, refreshedCount, skippedCount, savedMaterials, importedAt);
    }

    public async Task<MaterialSyncExecutionResult> ExecuteTaskAsync(
        Guid taskId,
        string actor,
        UserRole role,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? selectedAttributes = null)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken))
            throw new UnauthorizedAccessException("当前角色无权执行U9C料品同步。");

        if (selectedAttributes is not null)
        {
            var selectedTask = await materials.FindSyncTaskAsync(taskId, cancellationToken)
                ?? throw new PdmNotFoundException("同步任务不存在。");
            if (selectedTask.Operation != MaterialSyncOperation.Update || selectedAttributes.Count == 0)
                throw new PdmRuleException("请至少确认一个需要修改的U9C属性。");
            using var payload = JsonDocument.Parse(selectedTask.PayloadJson);
            var attributes = payload.RootElement[0].GetProperty("Attributes").EnumerateArray().ToArray();
            if (selectedAttributes.Any(name => !attributes.Any(item => item.GetProperty("AttributeName").GetString() == name)))
                throw new PdmRuleException("选择的属性不在当前修改请求中，请刷新后重试。");
            var selectedPayload = JsonSerializer.Serialize(new[] { new {
                Code = payload.RootElement[0].GetProperty("Code").GetString(),
                OtherID = selectedTask.CorrelationId,
                Attributes = attributes.Where(item => selectedAttributes.Contains(item.GetProperty("AttributeName").GetString()!)).ToArray()
            } });
            await materials.RetrySyncTaskAsync(taskId, selectedPayload,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(selectedPayload))),
                timeProvider.GetUtcNow(), cancellationToken);
        }

        var session = await CreateExecutionSessionAsync(cancellationToken);
        return await ExecuteApprovedTaskCoreAsync(taskId, actor, session, cancellationToken, allowUpdate: true);
    }

    public async Task<MaterialSyncExecutionResult> ExecuteApprovedTaskAsync(
        Guid taskId,
        string actor,
        CancellationToken cancellationToken)
    {
        if (client.WritesPaused) throw new PdmRuleException(U9RuntimePolicy.PausedMessage);
        try
        {
            var session = await CreateExecutionSessionAsync(cancellationToken);
            return await ExecuteApprovedTaskCoreAsync(taskId, actor, session, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var task = await materials.FindSyncTaskAsync(taskId, CancellationToken.None);
            if (task?.Status != MaterialSyncStatus.PreviewReady) throw;
            var message = error is PdmRuleException ? error.Message : "U9C连接或认证失败，PLM决定已保留，请核对连接后重试同步。";
            await materials.FailSyncTaskAsync(taskId, MaterialSyncStatus.Failed, message, null,
                new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "u9.material.sync.preflight-failed",
                    nameof(MaterialSyncTask), taskId.ToString(), error.ToString()), CancellationToken.None);
            throw new PdmRuleException(message);
        }
    }

    internal async Task<U9MaterialExecutionSession> CreateExecutionSessionAsync(CancellationToken cancellationToken)
    {
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        if (client.WritesPaused) throw new PdmRuleException(U9RuntimePolicy.PausedMessage);
        if (!configuration.WriteEnabled)
            throw new PdmRuleException("U9C料品真实写入尚未启用。请由管理员核对请求预览后显式开启。");
        if (!string.Equals(configuration.ItemCreatePath, U9MaterialContract.CreatePath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(configuration.ItemQueryPath, U9MaterialContract.QueryPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(configuration.ItemModifyPath, U9MaterialContract.ModifyPath, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("U9C料品Create/Modify/Query路径与已冻结的官方合同不一致。");
        if (string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext))
            throw new PdmRuleException("U9C应用密钥尚未配置。");
        var authentication = await client.AuthenticateAsync(new U9AuthenticationRequest(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            secretProtector.Unprotect(configuration.ClientSecretCiphertext)), cancellationToken);
        return new U9MaterialExecutionSession(configuration, authentication.Token);
    }

    internal async Task<MaterialSyncExecutionResult> ExecuteApprovedTaskCoreAsync(
        Guid taskId,
        string actor,
        U9MaterialExecutionSession session,
        CancellationToken cancellationToken,
        bool allowUpdate = false)
    {
        var configuration = session.Configuration;

        var existingTask = await materials.FindSyncTaskAsync(taskId, cancellationToken)
            ?? throw new PdmNotFoundException("U9C同步任务不存在。");
        if (existingTask.Operation is not (MaterialSyncOperation.Create or MaterialSyncOperation.Update or MaterialSyncOperation.SetAvailability))
            throw new PdmRuleException("当前同步任务类型不受支持。");
        var sourceMaterial = await materials.FindMaterialAsync(existingTask.MaterialId, cancellationToken)
            ?? throw new PdmNotFoundException("同步任务对应的物料主档不存在。");
        var availability = existingTask.Operation == MaterialSyncOperation.SetAvailability;
        if (existingTask.Operation != MaterialSyncOperation.Create && !allowUpdate && sourceMaterial.MasterOwner != MaterialMasterOwner.Pdm)
            throw new PdmRuleException("该料品尚未由PLM主控，请先对账或在料品管理中确认变更。");
        if (sourceMaterial.IsArchived && existingTask.Operation == MaterialSyncOperation.Create)
            throw new PdmRuleException("已归档料品不能同步到U9C。");
        if (sourceMaterial.ApprovalStatus != MaterialApprovalStatus.Approved && !availability)
            throw new PdmRuleException("只有已批准物料才能同步到U9C。");
        if (existingTask.Operation != MaterialSyncOperation.Create && !sourceMaterial.U9SyncConfirmed && sourceMaterial.SourceSystem != MaterialDataSource.U9C)
            throw new PdmRuleException("料品没有本系统实际写入U9C的确认凭据，不能执行修改。");
        if (availability && AvailabilityState(existingTask) == sourceMaterial.IsArchived)
            throw new PdmRuleException("启停任务与PLM当前决定不一致，请刷新并重试最新任务。");

        var u9UnitCode = U9MaterialPayloadFactory.ResolveUnitCode(sourceMaterial.UnitCode);
        if (!availability && !PayloadUsesUnitCode(existingTask, u9UnitCode))
            throw new PdmRuleException($"料品计量单位编码已变更为 {u9UnitCode}。请先点击“重试”重新生成请求预览和SHA-256，再执行同步。");

        if (existingTask.Operation == MaterialSyncOperation.Create && existingTask.Status != MaterialSyncStatus.NeedsReview)
        {
            var headerKind = sourceMaterial.Kind == MaterialKind.Product
                ? await U9MaterialCreationRules.FindHeaderKindAsync(materials, sourceMaterial.Id, cancellationToken) : null;
            var category = sourceMaterial.CategoryCode ?? sourceMaterial.U9CategoryCode ?? string.Empty;
            var rule = new MaterialCategoryRule(sourceMaterial.Kind, category, category, sourceMaterial.SupplyMode,
                true, actor, timeProvider.GetUtcNow());
            var currentPayload = U9MaterialPayloadFactory.CreatePayload(sourceMaterial, rule,
                configuration.OrganizationCode, existingTask.CorrelationId, u9UnitCode, headerKind);
            using var savedPayload = JsonDocument.Parse(existingTask.PayloadJson);
            if (U9MaterialCreationRules.Compare(currentPayload, U9MaterialCreationRules.ReadAttributes(savedPayload.RootElement[0])).Count > 0)
                throw new PdmRuleException("料品创建规则已更新；请先点击重试，重新生成并核对请求预览和SHA-256。未执行U9C写入。");
        }

        var task = await materials.BeginSyncTaskAsync(taskId, timeProvider.GetUtcNow(), cancellationToken);
        var writeAttempted = false;
        var writeResponseReceived = false;
        var postWriteVerificationStarted = false;
        var existingCodeFound = false;
        try
        {
            if (!availability && !session.ValidatedUnitCodes.Contains(u9UnitCode))
            {
                var uomQuery = await QueryUomsWithTokenRefreshAsync(
                    session, U9MaterialPayloadFactory.UomQueryPayload(u9UnitCode, task.CorrelationId), cancellationToken);
                if (uomQuery.ResponseCode != 0)
                    throw new PdmRuleException($"U9C计量单位查询失败（ResCode={uomQuery.ResponseCode}）：{uomQuery.ResponseMessage ?? "未返回错误说明"}。");
                if (!uomQuery.Units.Any(unit => string.Equals(unit.U9UomCode?.Trim(), u9UnitCode, StringComparison.OrdinalIgnoreCase)))
                    throw new PdmRuleException($"PLM计量单位编码 {u9UnitCode} 在U9C中不存在；未执行料品写入。");
                session.ValidatedUnitCodes.Add(u9UnitCode);
            }

            var query = await QueryItemsWithTokenRefreshAsync(
                session, U9MaterialPayloadFactory.QueryPayload(sourceMaterial.MaterialCode, task.CorrelationId), cancellationToken);
            if (query.ResponseCode != 0)
                throw new PdmRuleException($"U9C料品幂等查询失败（ResCode={query.ResponseCode}）：{query.ResponseMessage ?? "未返回错误说明"}。");

            var matchingItems = query.Items.Where(item =>
                string.Equals(item.U9ItemCode, sourceMaterial.MaterialCode, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matchingItems.Length > 1) throw new PdmRuleException("U9C返回多个同料号，无法确认唯一关联，未执行写入。");
            var existingItem = matchingItems.SingleOrDefault();
            if (existingTask.Operation != MaterialSyncOperation.Create && !string.IsNullOrWhiteSpace(sourceMaterial.U9ItemId)
                && !string.IsNullOrWhiteSpace(existingItem?.U9ItemId) && sourceMaterial.U9ItemId != existingItem.U9ItemId)
                throw new PdmRuleException("U9C内部标识与已有映射不一致，未执行写入；请先核对原料号和单据关联。");
            if (task.Operation == MaterialSyncOperation.Create
                && existingTask.Status == MaterialSyncStatus.NeedsReview
                && existingItem is null)
                throw new PdmRuleException($"U9C回查未找到待复核料号 {sourceMaterial.MaterialCode}；为避免重复创建，任务保持待复核，请人工核对U9C返回记录。");

            if (task.Operation == MaterialSyncOperation.Create && existingItem is not null)
            {
                existingCodeFound = true;

                var differences = CompareMappedFields(sourceMaterial, existingItem)
                    .Concat(U9MaterialCreationRules.Compare(task.PayloadJson, existingItem.CreationAttributes,
                        reconcileLegacyVirtualBom: true)).ToArray();
                if (differences.Length > 0)
                    throw new PdmRuleException($"U9C已存在待复核料号 {sourceMaterial.MaterialCode}，但字段仍不一致：{string.Join("；", differences)}");

                return await CompleteAsync(
                    task,
                    sourceMaterial,
                    existingItem.U9ItemId,
                    existingItem.U9ItemCode ?? sourceMaterial.MaterialCode,
                    created: false,
                    alreadyExisted: true,
                    updated: false,
                    actor,
                    cancellationToken, existingItem);
            }

            if (task.Operation != MaterialSyncOperation.Create && existingItem is null)
                throw new PdmRuleException("U9C不存在同料号，不能执行修改；请先核对创建任务和料号映射。");

            if (availability)
            {
                var state = U9MaterialContract.EffectiveState(existingItem!);
                if (state is null) throw new PdmRuleException("U9C未返回可确认的启停状态；PLM决定已保留，请核对接口后重试。");
                if (state == AvailabilityState(task))
                    return await CompleteAsync(task, sourceMaterial, existingItem!.U9ItemId, sourceMaterial.MaterialCode,
                        false, true, false, actor, cancellationToken, existingItem);
            }

            if (task.Operation == MaterialSyncOperation.Update)
                await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
                    "u9.material.attributes.confirm", nameof(PdmMaterial), sourceMaterial.Id.ToString(),
                    JsonSerializer.Serialize(new { before = existingItem, confirmedUpdate = task.PayloadJson })), cancellationToken);
            if (task.Operation == MaterialSyncOperation.Create && historyProtection is not null)
                await historyProtection.CheckMaterialAsync(sourceMaterial, cancellationToken, configuration);
            writeAttempted = true;
            var write = await PostBatchWithTokenRefreshAsync(
                session,
                task.Operation == MaterialSyncOperation.Create ? configuration.ItemCreatePath : configuration.ItemModifyPath,
                task.PayloadJson,
                cancellationToken);
            writeResponseReceived = true;
            var operationName = availability ? AvailabilityState(task) ? "启用" : "停用" : task.Operation == MaterialSyncOperation.Create ? "创建" : "修改";
            if (write.ResponseCode != 0 || write.Rows.Any(row => !row.IsSuccess))
            {
                await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "u9.material.sync.response",
                    nameof(MaterialSyncTask), task.Id.ToString(), JsonSerializer.Serialize(write)), CancellationToken.None);
                throw new PdmRuleException($"U9C拒绝料品{operationName}，PLM资料及启停决定已保留；请联系管理员核对U9C业务校验后重试。");
            }
            var resultRow = write.Rows.FirstOrDefault();
            postWriteVerificationStarted = true;
            var verifiedItem = await VerifyWrittenMaterialAsync(
                session,
                task,
                sourceMaterial,
                cancellationToken);

            return await CompleteAsync(
                task,
                sourceMaterial,
                verifiedItem.U9ItemId ?? resultRow?.U9ItemId ?? existingItem?.U9ItemId ?? sourceMaterial.U9ItemId,
                verifiedItem.U9ItemCode ?? resultRow?.U9ItemCode ?? existingItem?.U9ItemCode ?? sourceMaterial.MaterialCode,
                created: task.Operation == MaterialSyncOperation.Create,
                alreadyExisted: false,
                updated: task.Operation != MaterialSyncOperation.Create,
                actor,
                cancellationToken, verifiedItem);
        }
        catch (PdmRuleException exception)
        {
            var status = existingCodeFound || existingTask.Status == MaterialSyncStatus.NeedsReview
                || writeAttempted && (!writeResponseReceived || postWriteVerificationStarted)
                ? MaterialSyncStatus.NeedsReview
                : MaterialSyncStatus.Failed;
            var now = timeProvider.GetUtcNow();
            var audit = new AuditEntry(
                Guid.NewGuid(),
                now,
                actor,
                "u9.material.sync.failed",
                nameof(PdmMaterial),
                sourceMaterial.Id.ToString(),
                $"U9C料品同步{(status == MaterialSyncStatus.NeedsReview ? "结果不确定，需先回查" : "失败")}：{sourceMaterial.MaterialCode}；{exception.Message}");
            await materials.FailSyncTaskAsync(task.Id, status, exception.Message, null, audit, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            var status = existingTask.Status == MaterialSyncStatus.NeedsReview || writeAttempted
                ? MaterialSyncStatus.NeedsReview
                : MaterialSyncStatus.Failed;
            var now = timeProvider.GetUtcNow();
            var audit = new AuditEntry(
                Guid.NewGuid(), now, actor, "u9.material.sync.failed", nameof(PdmMaterial), sourceMaterial.Id.ToString(),
                $"U9C料品同步{(status == MaterialSyncStatus.NeedsReview ? "结果不确定，需先回查" : "失败")}：{sourceMaterial.MaterialCode}；{exception.Message}");
            const string message = "U9C连接或处理结果未能确认，PLM资料已保留；请核对同步状态后重试。";
            await materials.FailSyncTaskAsync(task.Id, status, message, null, audit, CancellationToken.None);
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            if (status == MaterialSyncStatus.Failed && U9MaterialTemporaryException.IsTransportFailure(exception))
                throw new U9MaterialTemporaryException("U9C连接暂时不可用，本次未发出料品写入请求。");
            if (exception is OperationCanceledException) throw;
            throw new PdmRuleException(message);
        }
    }

    private async Task<U9ItemReference> VerifyWrittenMaterialAsync(
        U9MaterialExecutionSession session,
        MaterialSyncTask task,
        PdmMaterial expected,
        CancellationToken cancellationToken)
    {
        var retryGaps = new[] { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) };
        IReadOnlyList<string> lastDifferences = ["U9C写后查询未返回料品。"];
        foreach (var delay in retryGaps)
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
            U9ItemQueryResult query;
            try
            {
                query = await QueryItemsWithTokenRefreshAsync(
                    session,
                    U9MaterialPayloadFactory.QueryPayload(expected.MaterialCode, $"{task.CorrelationId}-verify"),
                    cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                lastDifferences = [$"U9C写后查询失败：{exception.Message}"];
                continue;
            }
            if (query.ResponseCode != 0)
            {
                lastDifferences = [$"U9C写后查询失败（ResCode={query.ResponseCode}）：{query.ResponseMessage ?? "未返回错误说明"}"];
                continue;
            }
            var actual = query.Items.FirstOrDefault(item => SameCode(item.U9ItemCode, expected.MaterialCode));
            if (actual is null)
            {
                lastDifferences = [$"U9C写后查询未找到料号 {expected.MaterialCode}。"];
                continue;
            }
            if (task.Operation == MaterialSyncOperation.SetAvailability)
            {
                if (U9MaterialContract.EffectiveState(actual) == AvailabilityState(task)) return actual;
                lastDifferences = ["U9C启停状态尚未与PLM决定一致。"];
                continue;
            }
            var differences = CompareMappedFields(expected, actual).Where(difference => task.Operation != MaterialSyncOperation.Update
                || IsSelectedUpdateDifference(task.PayloadJson, difference)).Concat(task.Operation == MaterialSyncOperation.Create
                ? U9MaterialCreationRules.Compare(task.PayloadJson, actual.CreationAttributes) : []).ToArray();
            if (task.Operation == MaterialSyncOperation.Update)
            {
                using var payload = JsonDocument.Parse(task.PayloadJson);
                if (payload.RootElement[0].GetProperty("Attributes").EnumerateArray().Any(attribute => attribute.GetProperty("AttributeName").GetString() == "Effective.IsEffective")
                    && U9MaterialContract.EffectiveState(actual) != !expected.IsArchived)
                    differences = [.. differences, "U9C启停状态尚未与PLM决定一致。"];
            }
            if (differences.Length == 0) return actual;
            lastDifferences = differences;
        }
        throw new PdmRuleException($"U9C写入已返回，但写后回查未确认字段一致，任务进入待复核：{string.Join("；", lastDifferences)}");
    }

    public static bool AvailabilityState(MaterialSyncTask task)
    {
        using var json = JsonDocument.Parse(task.PayloadJson);
        var attributes = json.RootElement[0].GetProperty("Attributes");
        if (attributes.GetArrayLength() != 1 || attributes[0].GetProperty("AttributeName").GetString() != "Effective.IsEffective"
            || !bool.TryParse(attributes[0].GetProperty("AttributeValue").GetString(), out var enabled))
            throw new PdmRuleException("启停请求内容无效，请重新发起启用或停用。");
        return enabled;
    }

    private async Task<U9UomQueryResult> QueryUomsWithTokenRefreshAsync(
        U9MaterialExecutionSession session,
        string payloadJson,
        CancellationToken cancellationToken)
    {
        var result = await client.QueryUomsAsync(
            session.Configuration.BaseUrl, session.Token, payloadJson, cancellationToken);
        if (result.ResponseCode != ExpiredU9TokenResponseCode) return result;

        await RefreshSessionTokenAsync(session, cancellationToken);
        return await client.QueryUomsAsync(
            session.Configuration.BaseUrl, session.Token, payloadJson, cancellationToken);
    }

    private async Task<U9ItemQueryResult> QueryItemsWithTokenRefreshAsync(
        U9MaterialExecutionSession session,
        string payloadJson,
        CancellationToken cancellationToken)
    {
        var result = await client.QueryItemsAsync(
            session.Configuration.BaseUrl, session.Configuration.ItemQueryPath,
            session.Token, payloadJson, cancellationToken);
        if (result.ResponseCode != ExpiredU9TokenResponseCode) return result;

        await RefreshSessionTokenAsync(session, cancellationToken);
        return await client.QueryItemsAsync(
            session.Configuration.BaseUrl, session.Configuration.ItemQueryPath,
            session.Token, payloadJson, cancellationToken);
    }

    private async Task<U9BusinessBatchResult> PostBatchWithTokenRefreshAsync(
        U9MaterialExecutionSession session,
        string path,
        string payloadJson,
        CancellationToken cancellationToken)
    {
        var result = await client.PostBatchAsync(
            session.Configuration.BaseUrl, path, session.Token, payloadJson, cancellationToken);
        if (result.ResponseCode != ExpiredU9TokenResponseCode) return result;

        await RefreshSessionTokenAsync(session, cancellationToken);
        return await client.PostBatchAsync(
            session.Configuration.BaseUrl, path, session.Token, payloadJson, cancellationToken);
    }

    private async Task RefreshSessionTokenAsync(
        U9MaterialExecutionSession session,
        CancellationToken cancellationToken)
    {
        var configuration = session.Configuration;
        var authentication = await client.AuthenticateAsync(new(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            secretProtector.Unprotect(configuration.ClientSecretCiphertext)), cancellationToken);
        session.UpdateToken(authentication.Token);
    }

    private static IReadOnlyList<string> CompareMappedFields(PdmMaterial expected, U9ItemReference actual)
    {
        var differences = new List<string>();
        CompareText("名称", expected.Name, actual.U9ItemName, differences);
        CompareCode("料号", expected.MaterialCode, actual.U9ItemCode, differences);
        CompareCode("U9分类", expected.CategoryCode ?? expected.U9CategoryCode, actual.U9CategoryCode, differences);
        CompareCode("计量单位", U9MaterialPayloadFactory.ResolveUnitCode(expected.UnitCode), actual.U9UnitCode, differences);
        CompareText("型号/规格", expected.Specification, actual.U9Specification, differences);
        CompareText("品牌", expected.Brand, actual.U9Brand, differences);
        return differences;
    }

    private static bool IsSelectedUpdateDifference(string payloadJson, string difference)
    {
        if (difference.StartsWith("料号 ", StringComparison.Ordinal)) return true;
        var names = new Dictionary<string, string> { ["名称"] = "Name", ["型号/规格"] = "SPECS",
            ["U9分类"] = "MainItemCategory", ["计量单位"] = "InventoryUOM",
            ["品牌"] = $"DescFlexField.{U9MaterialContract.BrandPublicSegment}" };
        using var payload = JsonDocument.Parse(payloadJson);
        return names.Any(pair => difference.StartsWith(pair.Key + " ", StringComparison.Ordinal)
            && payload.RootElement[0].GetProperty("Attributes").EnumerateArray()
                .Any(attribute => attribute.GetProperty("AttributeName").GetString() == pair.Value));
    }

    private static void CompareText(string field, string? expected, string? actual, ICollection<string> differences)
    {
        if (!string.Equals(NormalizeText(expected), NormalizeText(actual), StringComparison.Ordinal))
            differences.Add($"{field} PLM={Display(expected)} U9C={Display(actual)}");
    }

    private static void CompareCode(string field, string? expected, string? actual, ICollection<string> differences)
    {
        if (!SameCode(expected, actual)) differences.Add($"{field} PLM={Display(expected)} U9C={Display(actual)}");
    }

    private static bool SameCode(string? left, string? right) =>
        string.Equals(NormalizeText(left), NormalizeText(right), StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();


    private static string Display(object? value) => value?.ToString() ?? "<空>";

    private static bool PayloadUsesUnitCode(MaterialSyncTask task, string expectedCode)
    {
        try
        {
            using var document = JsonDocument.Parse(task.PayloadJson);
            var row = document.RootElement[0];
            if (task.Operation == MaterialSyncOperation.Create)
                return row.TryGetProperty("InventoryUOM", out var inventoryUom)
                    && inventoryUom.TryGetProperty("Code", out var code)
                    && string.Equals(code.GetString()?.Trim(), expectedCode, StringComparison.OrdinalIgnoreCase);

            if (!row.TryGetProperty("Attributes", out var attributes)) return false;
            foreach (var attribute in attributes.EnumerateArray())
            {
                if (!attribute.TryGetProperty("AttributeName", out var name)
                    || !string.Equals(name.GetString(), "InventoryUOM", StringComparison.OrdinalIgnoreCase)) continue;
                return attribute.TryGetProperty("EntityValue", out var entityValue)
                    && entityValue.TryGetProperty("Code", out var code)
                    && string.Equals(code.GetString()?.Trim(), expectedCode, StringComparison.OrdinalIgnoreCase);
            }
            return true; // 本次修改未选择单位，不应要求请求携带单位。
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<MaterialSyncExecutionResult> CompleteAsync(
        MaterialSyncTask task,
        PdmMaterial material,
        string? u9ItemId,
        string u9ItemCode,
        bool created,
        bool alreadyExisted,
        bool updated,
        string actor,
        CancellationToken cancellationToken,
        U9ItemReference? verifiedItem = null)
    {
        var now = timeProvider.GetUtcNow();
        var preview = JsonSerializer.Serialize(new
        {
            responseCode = 0,
            u9ItemId,
            u9ItemCode,
            created,
            alreadyExisted,
            updated
        }, JsonOptions);
        var audit = new AuditEntry(
            Guid.NewGuid(),
            now,
            actor,
            updated ? "u9.material.sync.updated" : alreadyExisted ? "u9.material.sync.idempotent-hit" : "u9.material.sync.created",
            nameof(PdmMaterial),
            material.Id.ToString(),
            updated
                ? $"U9C料品修改成功：{material.MaterialCode}"
                : alreadyExisted
                ? $"U9C已存在同料号，幂等回写成功：{material.MaterialCode} → {u9ItemCode}"
                : $"U9C料品创建成功：{material.MaterialCode} → {u9ItemCode}");
        var completed = await materials.CompleteSyncTaskAsync(
            task.Id,
            u9ItemId,
            u9ItemCode,
            preview,
            audit,
            cancellationToken);
        var reconciled = verifiedItem is null ? completed.Material : await materials.UpsertU9MaterialAsync(
            MaterialMasterReconciliation.Snapshot(completed.Material, verifiedItem, now), cancellationToken);
        return new MaterialSyncExecutionResult(reconciled, completed.Task, created, alreadyExisted, updated);
    }

    private static IReadOnlyList<string> NormalizeSampleCategories(IReadOnlyList<string>? categoryCodes)
    {
        var normalized = (categoryCodes ?? []).Select(value => value?.Trim() ?? string.Empty)
            .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (normalized.Length == 0) throw new PdmRuleException("请至少选择一个料品分类。");
        var unsupported = normalized.Where(value => !SampleCategoryCodes.Contains(value)).ToArray();
        if (unsupported.Length > 0) throw new PdmRuleException($"样本同步仅允许分类0101、0102、0204；不支持：{string.Join('、', unsupported)}。");
        return normalized;
    }

    private static MaterialSupplyMode ResolveSupplyMode(int? itemFormAttribute, MaterialSupplyMode fallback) => itemFormAttribute switch
    {
        9 => MaterialSupplyMode.Purchase,
        10 => MaterialSupplyMode.Manufacture,
        4 => MaterialSupplyMode.Outsource,
        _ => fallback
    };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
