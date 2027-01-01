using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed record MaterialValidationLinkRequest(IReadOnlyList<Guid>? ExpectedItemIds, IReadOnlyList<Guid>? ItemIds);

public static class MaterialEndpointExtensions
{
    public static void MapPdmMaterialEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/materials/{materialId:guid}/validation-links", async (Guid materialId, HttpContext context, MaterialValidationLinkService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ReadAsync(materialId, actor, role, ct));
        });
        api.MapPut("/materials/{materialId:guid}/validation-links", async (Guid materialId, MaterialValidationLinkRequest request, HttpContext context, MaterialValidationLinkService service, CancellationToken ct) =>
        {
            if (request.ExpectedItemIds is null || request.ItemIds is null) throw new PdmRuleException("请提供原关联及本次选择的验证内容。");
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveAsync(materialId, request.ExpectedItemIds, request.ItemIds, actor, role, ct));
        });
        api.MapGet("/materials/notification-permission", async (HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(new { enabled = await MaterialNotificationPolicy.CanReceiveAsync(repository, actor, role, ct) });
        });

        api.MapGet("/materials", async (string? query, string? categoryCode, bool? includeArchived, int? limit, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.ListMaterialsAsync(query, categoryCode, includeArchived ?? false, limit ?? 100, actor, role, cancellationToken)).Select(MapMaterial));
        });

        api.MapGet("/materials/matches", async (string field, string value, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.MatchApprovedMaterialsAsync(field, value, actor, role, cancellationToken)).Select(MapMaterial));
        });

        api.MapGet("/materials/brands", async (string? query, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ListMaterialBrandsAsync(query, actor, role, cancellationToken));
        });

        api.MapGet("/materials/page", async (string? query, string? nameFilter, string? specificationFilter, string? codeFilter, string? categoryCode, string? brand, bool? includeArchived, int? page, int? pageSize, string? createdAtOrder, bool? ordinaryOnly, string? sortBy, string? sortOrder, string? picker, string? bomKind, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            MaterialPickerFilter? filter = (picker, bomKind) switch
            {
                (null, null) => null,
                ("stockedMaterial", null) => new(null),
                ("bomReference", "Standard") => new(MaterialKind.Standard),
                ("bomReference", "NonStandard") => new(MaterialKind.NonStandard),
                ("bomReference", "Electrical") => new(MaterialKind.Electrical),
                _ => throw new PdmRuleException("选料范围或 BOM 分类不受支持。")
            };
            var result = await service.ListMaterialPageAsync(query, categoryCode, brand, includeArchived ?? false, page ?? 1, pageSize ?? 50, actor, role, cancellationToken, createdAtOrder, ordinaryOnly ?? false, sortBy, sortOrder, filter,
                new MaterialFieldFilter(nameFilter, specificationFilter, codeFilter));
            return Results.Ok(new
            {
                Items = result.Items.Select(MapMaterial),
                result.Total,
                result.Page,
                result.PageSize,
                result.BrandOptions
            });
        });

        api.MapGet("/materials/bom-headers", async (HttpContext context, BomHeaderService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ListMaterialDirectoryAsync(actor, role, cancellationToken));
        });

        api.MapPost("/materials/bom-headers/removal-preview", async (BomHeaderRemovalRequest request, HttpContext context, BomHeaderService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.PreviewRemovalAsync(request, actor, role, ct));
        });

        api.MapPost("/materials/bom-headers/remove", async (BomHeaderRemovalRequest request, HttpContext context, BomHeaderService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.RemoveHeaderAsync(request, actor, role, ct));
        });

        api.MapGet("/materials/pending-approval", async (HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.ListPendingMasterMaterialsAsync(actor, role, cancellationToken)).Select(MapMaterial));
        });

        api.MapGet("/materials/{materialId:guid}/attachments", async (Guid materialId, string? kind, HttpContext context, MaterialAttachmentService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            MaterialAttachmentKind? parsedKind = string.IsNullOrWhiteSpace(kind) ? null : Parse<MaterialAttachmentKind>(kind, "附件类型");
            return Results.Ok((await service.ListAsync(materialId, parsedKind, actor, role, cancellationToken)).Select(MapAttachment));
        });

        api.MapPost("/materials/{materialId:guid}/attachments/uploads", async (Guid materialId, StartMaterialAttachmentUploadRequest request, HttpContext context, MaterialAttachmentService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var session = await service.StartUploadAsync(materialId, Parse<MaterialAttachmentKind>(request.Kind, "附件类型"), request.FileName, request.TotalLength, request.Sha256, actor, role, cancellationToken);
            return Results.Ok(MapAttachmentUploadSession(session));
        });

        api.MapPut("/material-attachment-uploads/{sessionId:guid}/chunks/{chunkIndex:int}", async (Guid sessionId, int chunkIndex, HttpRequest request, HttpContext context, MaterialAttachmentService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapAttachmentUploadSession(await service.WriteChunkAsync(sessionId, chunkIndex, request.Body, actor, role, cancellationToken)));
        });

        api.MapPost("/material-attachment-uploads/{sessionId:guid}/complete", async (Guid sessionId, HttpContext context, MaterialAttachmentService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapAttachment(await service.CompleteUploadAsync(sessionId, actor, role, cancellationToken)));
        });

        api.MapGet("/materials/{materialId:guid}/attachments/{attachmentId:guid}/file", async (Guid materialId, Guid attachmentId, HttpContext context, MaterialAttachmentService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var download = await service.OpenDownloadAsync(materialId, attachmentId, actor, role, cancellationToken);
            return Results.File(download.Content, "application/octet-stream", download.Attachment.OriginalFileName, enableRangeProcessing: true);
        });

        api.MapDelete("/materials/{materialId:guid}/attachments/{attachmentId:guid}", async (Guid materialId, Guid attachmentId, HttpContext context, MaterialAttachmentService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await service.DeleteAsync(materialId, attachmentId, actor, role, cancellationToken);
            return Results.NoContent();
        });

        api.MapPost("/materials/{materialId:guid}/attachments/{attachmentId:guid}/enable", async (Guid materialId, Guid attachmentId, EnableDrawingRequest request, HttpContext context, MaterialAttachmentService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapAttachment(await service.EnableAsync(materialId, attachmentId, request.ExpectedEnabledId, actor, role, ct)));
        });

        api.MapPut("/materials/{materialId:guid}/cover", async (Guid materialId, SetMaterialCoverRequest request, HttpContext context, MaterialAttachmentService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapMaterial(await service.SetCoverAsync(materialId, request.AttachmentId, request.ExpectedRowVersion, actor, role, cancellationToken)));
        });

        api.MapPut("/materials/{materialId:guid}/images", async (Guid materialId, ReplaceMaterialImagesRequest request, HttpContext context, MaterialAttachmentService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapMaterial(await service.ReplaceImagesAsync(materialId, request.AttachmentIds, request.CoverAttachmentId, request.ExpectedRowVersion, actor, role, cancellationToken)));
        });

        api.MapPost("/materials", async (SaveMaterialRequest request, HttpContext context, MaterialService service, MaterialSyncBatchService syncBatches, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var created = await service.CreateWithApprovalPolicyAsync(ToCommand(request), actor, role, cancellationToken);
            if (created.Task?.Status is MaterialSyncStatus.PreviewReady or MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview)
                await syncBatches.CreateAutomaticAsync([created.Task.Id], actor, cancellationToken);
            return Results.Ok(MapMaterial(created.Material));
        });

        api.MapPost("/materials/import/preview", async (IFormFile file, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            ValidateMaterialImportFile(file);
            var (actor, role) = CurrentUser(context.User);
            await using var input = file.OpenReadStream();
            var rows = ReadMaterialImportWorkbook(input);
            return Results.Ok(await service.PreviewImportAsync(rows, actor, role, cancellationToken));
        }).DisableAntiforgery();

        api.MapPost("/materials/import", async (IFormFile file, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            ValidateMaterialImportFile(file);
            var (actor, role) = CurrentUser(context.User);
            await using var input = file.OpenReadStream();
            var rows = ReadMaterialImportWorkbook(input);
            var result = await service.ImportAsync(rows, actor, role, cancellationToken);
            return Results.Ok(new { result.ImportedCount, Materials = result.Materials.Select(MapMaterial) });
        }).DisableAntiforgery();

        api.MapPut("/materials/{materialId:guid}", async (Guid materialId, SaveMaterialRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapMaterial(await service.UpdateAsync(materialId, ToCommand(request), actor, role, cancellationToken)));
        });

        api.MapPost("/materials/{materialId:guid}/classify-u9", async (Guid materialId, ClassifyU9MaterialRequest request, HttpContext context,
            MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapMaterial(await service.ClassifyU9MaterialAsync(materialId, Parse<MaterialKind>(request.Kind, "PLM业务分类"), request.ExpectedRowVersion,
                actor, role, cancellationToken)));
        });

        api.MapPost("/materials/{materialId:guid}/change", async (Guid materialId, SaveMaterialRequest request, HttpContext context, MaterialService service, MaterialSyncBatchService syncBatches, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var changed = await service.ChangeApprovedAsync(materialId, ToCommand(request), actor, role, cancellationToken);
            if (changed.Task is not null) await syncBatches.CreateAutomaticAsync([changed.Task.Id], actor, cancellationToken);
            return Results.Ok(new { Material = MapMaterial(changed.Material), Task = changed.Task is null ? null : MapTask(changed.Task) });
        });

        api.MapPost("/materials/{materialId:guid}/reconcile-u9", async (Guid materialId, long expectedRowVersion, bool? synchronize,
            HttpContext context, MaterialService service, IMaterialRepository materials, IPdmRepository repository, U9MaterialIntegrationService integration,
            MaterialSyncBatchService syncBatches, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken))
                throw new UnauthorizedAccessException("当前角色无权接管或同步料品主数据。");
            var material = await materials.FindMaterialAsync(materialId, cancellationToken) ?? throw new PdmNotFoundException("料品主档不存在。");
            var query = await integration.QueryByCodeAsync(material.MaterialCode, actor, role, cancellationToken);
            var matches = query.Items.Where(item => string.Equals(item.U9ItemCode?.Trim(), material.MaterialCode, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (query.ResponseCode != 0 || matches.Length != 1) throw new PdmRuleException("U9C未返回唯一同号料品，PLM资料已保留，请核对后重试对账。");
            var result = await service.ReconcileMasterAsync(materialId, expectedRowVersion, matches[0], synchronize ?? false, actor, role, cancellationToken);
            if (result.Task is not null) await syncBatches.CreateAutomaticAsync([result.Task.Id], actor, cancellationToken);
            return Results.Ok(new { Material = MapMaterial(result.Material), Task = result.Task is null ? null : MapTask(result.Task) });
        });

        api.MapDelete("/materials/{materialId:guid}", async (Guid materialId, long expectedRowVersion, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var result = await service.RemoveAsync(materialId, expectedRowVersion, actor, role, cancellationToken);
            return Results.Ok(new { Material = MapMaterial(result.Material), result.Deleted, result.Archived });
        });

        api.MapGet("/materials/{materialId:guid}/removal-readiness", async (Guid materialId, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.InspectRemovalAsync(materialId, actor, role, cancellationToken));
        });

        api.MapPost("/materials/{materialId:guid}/archive", async (Guid materialId, long expectedRowVersion, HttpContext context, MaterialService service, MaterialSyncBatchService syncBatches, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var changed = await service.SetAvailabilityAsync(materialId, expectedRowVersion, false, actor, role, cancellationToken);
            if (changed.Task is not null) await syncBatches.CreateAutomaticAsync([changed.Task.Id], actor, cancellationToken);
            return Results.Ok(MapMaterial(changed.Material));
        });

        api.MapPost("/materials/{materialId:guid}/reactivate", async (Guid materialId, long expectedRowVersion, HttpContext context, MaterialService service, MaterialSyncBatchService syncBatches, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var changed = await service.SetAvailabilityAsync(materialId, expectedRowVersion, true, actor, role, cancellationToken);
            if (changed.Task is not null) await syncBatches.CreateAutomaticAsync([changed.Task.Id], actor, cancellationToken);
            return Results.Ok(MapMaterial(changed.Material));
        });

        api.MapPost("/materials/link-bom-batch", async (LinkBomMaterialsRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapMaterial(await service.LinkBomMaterialsAsync(request.ProjectId, request.BomItemIds, request.MaterialId, actor, role, cancellationToken, request.RequireMatchingCode)));
        });

        api.MapPost("/materials/link-bom", async (LinkBomMaterialRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapMaterial(await service.LinkBomMaterialAsync(new(request.ProjectId, request.BomItemId, request.MaterialId, request.RequireMatchingCode), actor, role, cancellationToken)));
        });

        api.MapPost("/materials/from-bom", async (CreateMaterialFromBomRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapMaterial(await service.CreateFromBomAsync(new(request.ProjectId, request.BomItemId), actor, role, cancellationToken)));
        });

        api.MapPost("/material-code/validate", async (ValidateBomMaterialCodesRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.ValidateStandardBomMaterialCodesAsync(request.ProjectId, request.Items,
                actor, role, cancellationToken, request.Kind)).Select(MapResolution));
        });

        api.MapPost("/material-code/resolve", async (ResolveMaterialCodesRequest request, HttpContext context, MaterialService service, PdmWorkflowService workflow, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var results = await service.ResolveStandardBomMaterialsAsync(new(request.ProjectId, request.BomItemIds), actor, role, cancellationToken);
            // 打开、刷新 BOM 时只返回核对结果，只有明确要求应用匹配才允许关联料品和排队写回图档。
            if (!request.ApplyMatches || !await ProjectPermissionPolicy.CanAsync(repository, request.ProjectId, actor, role, PermissionCodes.BomEdit, cancellationToken))
                return Results.Ok(results.Select(MapResolution));
            var editableKinds = new Dictionary<BomKind, bool>();
            foreach (var result in results.Where(item => item.Status == MaterialCodeResolutionStatus.Matched && item.Material?.U9SyncConfirmed == true))
            {
                var bomItem = await repository.FindBomItemAsync(request.ProjectId, result.BomItemId, cancellationToken);
                if (bomItem is null) continue;
                if (!editableKinds.TryGetValue(bomItem.Kind, out var canEdit))
                    editableKinds[bomItem.Kind] = canEdit = await ProjectPermissionPolicy.CanAsync(repository, request.ProjectId, actor, role,
                        bomItem.Kind == BomKind.Electrical ? PermissionCodes.BomElectricalEdit : PermissionCodes.BomMechanicalEdit, cancellationToken);
                if (!canEdit) continue;
                await service.LinkAutomaticallyMatchedBomMaterialAsync(new(request.ProjectId, result.BomItemId, result.Material!.Id), actor, role, cancellationToken);
                await workflow.ApplyAutomaticallyMatchedMaterialCodeToBomAsync(request.ProjectId, result.BomItemId, result.Material.MaterialCode, actor, cancellationToken);
            }
            return Results.Ok(results.Select(MapResolution));
        });

        api.MapPost("/material-code/applications", async (ApplyMaterialCodesRequest request, HttpContext context, MaterialService service, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var results = await service.ApplyForMaterialCodesAsync(new(request.ProjectId, request.BomItemIds), actor, role, cancellationToken);
            foreach (var result in results.Where(item => item.Status == MaterialCodeResolutionStatus.Matched && item.Material?.U9SyncConfirmed == true))
            {
                await service.LinkAutomaticallyMatchedBomMaterialAsync(new(request.ProjectId, result.BomItemId, result.Material!.Id), actor, role, cancellationToken);
                await workflow.ApplyAutomaticallyMatchedMaterialCodeToBomAsync(request.ProjectId, result.BomItemId, result.Material.MaterialCode, actor, cancellationToken);
            }
            return Results.Ok(results.Select(MapResolution));
        });

        api.MapGet("/material-code/applications", async (Guid? projectId, string? status, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            MaterialCodeApplicationStatus? parsedStatus = string.IsNullOrWhiteSpace(status) ? null : Parse<MaterialCodeApplicationStatus>(status, "申请状态");
            // 全局待审批查询用于消息中心；管理页和项目申请仍返回完整记录。
            if (projectId is null && parsedStatus == MaterialCodeApplicationStatus.Pending
                && TenantContext.Current?.HasPermission(AuthorizationActions.BusinessNotifications) != true) return Results.Ok(Array.Empty<object>());
            var inbox = projectId is null && parsedStatus == MaterialCodeApplicationStatus.Pending;
            var applications = await service.ListCodeApplicationsAsync(projectId, parsedStatus, actor, role, cancellationToken, businessInbox: inbox);
            return Results.Ok(applications.Where(application => !inbox
                || application.CanDecide == true || application.CanEmergencyDecide).Select(MapApplication));
        });

        api.MapPost("/material-code/applications/{applicationId:guid}/withdraw", async (Guid applicationId, WithdrawMaterialCodeApplicationRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapApplication(await service.WithdrawMaterialCodeApplicationAsync(applicationId, request.ExpectedRowVersion, actor, role, cancellationToken)));
        });

        api.MapPost("/material-code/applications/{applicationId:guid}/decision", async (Guid applicationId, DecideMaterialCodeApplicationRequest request, HttpContext context, MaterialService service, MaterialSyncBatchService syncBatches, ApprovalU9AutomationService automation, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var result = await service.DecideMaterialCodeApplicationAsync(applicationId, request.ExpectedRowVersion, request.Approved, request.Comment, actor, role, cancellationToken, request.CategoryCode, request.EmergencySubstitute, request.EmergencyReason, request.BusinessNote);
            var finalApproved = request.Approved && result.Application.Status == MaterialCodeApplicationStatus.Approved;
            MaterialSyncBatch? automaticBatch = null;
            ApprovalU9AutomationResult? automationResult = null;
            if (finalApproved && result.Application.BomHeaderKind is not null && result.Task is not null)
            {
                automaticBatch = await syncBatches.CreateAsync([result.Task.Id], actor, role, cancellationToken);
                automationResult = new ApprovalU9AutomationResult(
                    ApprovalU9AutomationStage.NotRequested,
                    "BOM料号已批准，U9C料品与BOM自动同步已排队，无需再次确认。",
                    null,
                    []);
            }
            else if (finalApproved && result.Application.BomHeaderKind is not null && result.Material?.U9SyncConfirmed == true)
            {
                automationResult = await automation.ContinueAfterMaterialSyncAsync(result.Application.ProjectId, actor, cancellationToken);
            }
            else if (finalApproved)
            {
                // 普通料品：批准后同样自动排队同步U9C，失败项仍留在第二步列表可人工重试。
                automaticBatch = await syncBatches.QueueApprovedBomItemAsync(result.Application, result.Task, actor, cancellationToken);
                if (automaticBatch is not null)
                {
                    automationResult = new ApprovalU9AutomationResult(
                        ApprovalU9AutomationStage.NotRequested,
                        "PLM料号已批准，U9C料品同步已自动排队；进度与失败原因见第二步列表。",
                        null,
                        []);
                }
                else
                {
                    automationResult = new ApprovalU9AutomationResult(
                        ApprovalU9AutomationStage.NotRequested,
                        result.Material?.U9SyncConfirmed == true ? "料号已回填，U9C 已同步。"
                            : "料号已回填，尚未确认 U9C 同步，请在料品同步列表核对。",
                        null,
                        []);
                }
            }
            if (request.Approved && !finalApproved)
                automationResult = new ApprovalU9AutomationResult(ApprovalU9AutomationStage.NotRequested, "当前节点已通过，等待后续审批；尚未生成料号或同步任务。", null, []);
            return Results.Ok(new
            {
                Application = MapApplication(result.Application),
                Material = result.Material is null ? null : MapMaterial(result.Material),
                Task = result.Task is null ? null : MapTask(result.Task),
                Automation = automationResult,
                AutomaticBatch = automaticBatch is null ? null : MapSyncBatch(automaticBatch)
            });
        });

        api.MapPost("/material-code/projects/{projectId:guid}/u9-continue", async (Guid projectId, HttpContext context, IPdmRepository repository, ApprovalU9AutomationService automation, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ApprovalDecide, cancellationToken))
                return Results.Forbid();
            return Results.Ok(await automation.ContinueAfterMaterialSyncAsync(projectId, actor, cancellationToken));
        });

        api.MapPost("/materials/{materialId:guid}/approve", async (Guid materialId, long expectedRowVersion, HttpContext context, MaterialService service, MaterialSyncBatchService syncBatches, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var approved = await service.ApproveAsync(materialId, expectedRowVersion, actor, role, cancellationToken);
            MaterialSyncBatch? automaticBatch = null;
            if (approved.Task is not null
                && approved.Task.Status is MaterialSyncStatus.PreviewReady or MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview)
                automaticBatch = await syncBatches.CreateAutomaticAsync([approved.Task.Id], actor, cancellationToken);
            return Results.Ok(new
            {
                Material = MapMaterial(approved.Material),
                Task = approved.Task is null ? null : MapTask(approved.Task),
                AutomaticBatch = automaticBatch is null ? null : MapSyncBatch(automaticBatch)
            });
        });

        api.MapPost("/materials/{materialId:guid}/reject", async (Guid materialId, RejectMaterialRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapMaterial(await service.RejectAsync(materialId, request.ExpectedRowVersion, request.Comment, actor, role, cancellationToken)));
        });

        api.MapGet("/material-category-rules", async (HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.ListCategoryRulesAsync(actor, role, cancellationToken)).Select(MapRule));
        });

        api.MapGet("/material-categories", async (bool? includeHidden, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.ListCategoriesAsync(includeHidden ?? false, actor, role, cancellationToken)).Select(MapCategory));
        });

        api.MapGet("/material-numbering-settings", async (HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.GetNumberingSettingsAsync(actor, role, cancellationToken));
        });

        api.MapPut("/material-numbering-settings", async (UpdateMaterialNumberingSettingsRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.UpdateNumberingSettingsAsync(request.StartSequence, actor, role, cancellationToken));
        });

        api.MapGet("/material-approval-rules", async (HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.GetApprovalRulesAsync(actor, role, cancellationToken));
        });

        api.MapPut("/material-approval-rules", async (UpdateMaterialApprovalRulesRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.UpdateApprovalRulesAsync(
                request.Rules.Select(rule => new MaterialApprovalRule(rule.CategoryCode, rule.RequiresApproval)).ToArray(),
                actor, role, cancellationToken));
        });

        api.MapGet("/material-duplicate-rules", async (HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.GetDuplicateRulesAsync(actor, role, cancellationToken));
        });

        api.MapPut("/material-duplicate-rules", async (UpdateMaterialDuplicateRulesRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.UpdateDuplicateRulesAsync(
                request.Rules.Select(rule => new MaterialDuplicateRule(rule.CategoryCode, rule.Fields)).ToArray(),
                actor, role, cancellationToken));
        });

        api.MapPost("/material-categories", async (SaveMaterialCategoryRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapCategory(await service.SaveCategoryAsync(ToCommand(request), actor, role, cancellationToken)));
        });

        api.MapPut("/material-categories/{code}", async (string code, SaveMaterialCategoryRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            if (!string.Equals(code, request.Code, StringComparison.OrdinalIgnoreCase)) throw new PdmRuleException("分类编码创建后不可修改。");
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapCategory(await service.SaveCategoryAsync(ToCommand(request), actor, role, cancellationToken)));
        });

        api.MapPut("/material-categories/{code}/counter", async (string code, CalibrateMaterialCategoryCounterRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapCategory(await service.CalibrateCategoryCounterAsync(code, new(request.LastMaterialCode), actor, role, cancellationToken)));
        });

        api.MapPut("/material-category-rules/{kind}", async (string kind, SaveMaterialCategoryRuleRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var routeKind = Parse<MaterialKind>(kind, "PLM物料分类");
            var requestKind = Parse<MaterialKind>(request.PdmKind, "PLM物料分类");
            if (routeKind != requestKind) throw new PdmRuleException("路径中的PLM物料分类与请求内容不一致。");
            var (actor, role) = CurrentUser(context.User);
            var saved = await service.SaveCategoryRuleAsync(new(
                requestKind,
                request.U9CategoryCode,
                request.U9CategoryName,
                Parse<MaterialSupplyMode>(request.DefaultSupplyMode, "供给方式"),
                request.IsEnabled), actor, role, cancellationToken);
            return Results.Ok(MapRule(saved));
        });

        api.MapGet("/material-sync-tasks", async (bool? ordinaryOnly, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.ListSyncTasksAsync(actor, role, cancellationToken, ordinaryOnly ?? false)).Select(MapTask));
        });

        api.MapPost("/material-sync-tasks/{taskId:guid}/retry", async (Guid taskId, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapTask(await service.RetrySyncTaskAsync(taskId, actor, role, cancellationToken)));
        });

        api.MapPost("/material-sync-tasks/{taskId:guid}/execute", async (Guid taskId, HttpContext context, MaterialCodeSynchronizationService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var result = await service.SynchronizeTaskAsync(taskId, actor, role, cancellationToken);
            return Results.Ok(new
            {
                Material = MapMaterial(result.Material),
                Task = MapTask(result.Task),
                Created = result.ItemSync?.Created ?? false,
                AlreadyExisted = result.ItemSync?.AlreadyExisted ?? result.Material.U9SyncConfirmed,
                Updated = result.ItemSync?.Updated ?? false,
                Automation = result.Automation,
                Applications = result.Applications.Select(MapApplication),
                result.Completed,
                result.Message
            });
        });

        api.MapPost("/material-sync-batches", async (CreateMaterialSyncBatchRequest request, HttpContext context, MaterialSyncBatchService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapSyncBatch(await service.CreateAsync(request.TaskIds, actor, role, cancellationToken)));
        });

        api.MapGet("/material-sync-batches", async (HttpContext context, MaterialSyncBatchService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok((await service.ListRecentAsync(actor, role, cancellationToken)).Select(MapSyncBatch));
        });

        api.MapGet("/material-sync-batches/{batchId:guid}", async (Guid batchId, HttpContext context, MaterialSyncBatchService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(MapSyncBatch(await service.GetAsync(batchId, actor, role, cancellationToken)));
        });

        api.MapGet("/material-stock-plans", async (HttpContext context, IMaterialRepository materials, IPdmRepository repository, StockedMaterialQueryService stockedMaterials, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var allowed = false;
            foreach (var permission in new[] { PermissionCodes.MaterialView, PermissionCodes.StandardLibraryView, PermissionCodes.BomEdit, PermissionCodes.ProjectContentView })
                if (await repository.HasUserPermissionAsync(actor, role, permission, cancellationToken)) { allowed = true; break; }
            if (!allowed) throw new UnauthorizedAccessException("当前角色无权查看料品常备属性。");
            var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
            var items = await stockedMaterials.ListBusinessPlansAsync(TenantContext.CompanyId, cancellationToken);
            return Results.Ok(new { configuration.EnterpriseCode, configuration.OrganizationCode, Items = items });
        });

        api.MapGet("/u9-material-integration", async (HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.GetIntegrationSettingsAsync(actor, role, cancellationToken));
        });

        static object? PublicRun(U9MaterialFullSyncRun? latestRun) =>
            latestRun is null ? null : new
        {
            latestRun.Id,
            latestRun.TriggerKind,
            Status = latestRun.Status.ToString(),
            latestRun.CategoryCodes,
            latestRun.CategoryResults,
            latestRun.CategoryCount,
            latestRun.CompletedCategoryCount,
            latestRun.DiscoveredCount,
            latestRun.CreatedCount,
            latestRun.RefreshedCount,
            latestRun.SkippedCount,
            latestRun.FailedCategoryCount,
            latestRun.LastError,
            latestRun.StartedAt,
            latestRun.CompletedAt,
            Progress = latestRun.Progress is not { } progress ? null : new
            {
                progress.IsFull, progress.Resuming, progress.LastFullAt, progress.CategoryCode, progress.Stage,
                progress.Processed, progress.Total, progress.Reused, progress.UpdatedAt, progress.RemainingSeconds
            }
        };

        // Frequent progress checks only read the latest run, never recount all PLM materials.
        api.MapGet("/u9-material-full-sync/progress", async (
            HttpContext context, IPdmRepository repository, U9MaterialFullSyncService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, ct))
                throw new UnauthorizedAccessException("当前账号无权查看料品对账进度。");
            return Results.Ok(new { LatestRun = PublicRun(await service.GetLatestRunAsync(ct)) });
        });

        api.MapGet("/u9-material-full-sync/differences/{runId:guid}", async (
            Guid runId, HttpContext context, IPdmRepository repository, U9MaterialFullSyncService service,
            TimeProvider clock, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, ct)
                || !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialView, ct))
                throw new UnauthorizedAccessException("导出对账差异需要系统接口设置和查看料品管理权限。");
            var (run, rows) = await service.GetDifferencesAsync(runId, ct);
            var at = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8));
            var directory = await repository.GetOrganizationDirectoryAsync(ct);
            var name = directory.Users.FirstOrDefault(u => u.Username.Equals(actor, StringComparison.OrdinalIgnoreCase))?.DisplayName;
            var bytes = U9MaterialDifferenceWorkbook.Write(run, rows, at, string.IsNullOrWhiteSpace(name) ? "姓名待补充" : name, ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"U9C_料品对账差异_{at:yyyy-MM-dd}.xlsx");
        });

        api.MapGet("/u9-material-full-sync/status", async (
            HttpContext context,
            IPdmRepository repository,
            U9MaterialFullSyncService service,
            Upton.Pdm.Infrastructure.U9ScheduledSyncRuns runs,
            U9MaterialSyncTuning options,
            IU9SyncPolicyStore policies,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken))
                throw new UnauthorizedAccessException("当前角色无权查看U9C料品自动同步状态。");
            var (settings, categoryOptions, latestRun) = await service.GetStatusAsync(cancellationToken);
            var policy = await policies.ReadAsync("materials", null, cancellationToken);
            var now = timeProvider.GetUtcNow();
            var next = settings.AutoSyncEnabled && settings.CategoryCodes is not { Count: 0 } &&
                latestRun?.Status != U9MaterialFullSyncStatus.Running
                ? policy is null ? settings.NextRunAt(latestRun, now) : policy.Schedule.Next(latestRun?.StartedAt, now)
                : null;
            var categories = categoryOptions.Where(category => category.Selected)
                .Select(category => new { category.Code, category.Name })
                .ToArray();
            return Results.Ok(new
            {
                ScheduleTime = settings.ScheduleTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                MaterialU9SyncHostedService.CheckIntervalMinutes,
                RetryIntervalMinutes = policy?.RetryMinutes ?? U9MaterialFullSyncSettings.RetryIntervalMinutes,
                Settings = MapMaterialFullSyncSettings(settings),
                NextRunAt = next,
                Categories = categories,
                CategoryOptions = categoryOptions,
                LastSuccessAt = latestRun is { Status: U9MaterialFullSyncStatus.Succeeded, CompletedAt: not null }
                    ? latestRun.CompletedAt
                    : await runs.LastSuccessAsync(Upton.Pdm.Infrastructure.U9ScheduledSyncKind.Materials, cancellationToken),
                CanExportDifferences = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialView, cancellationToken),
                FullIntervalHours = policy?.FullCheckHours ?? Math.Clamp(options.FullIntervalHours, 1, 8760),
                IdleMinutes = policy?.TimeoutMinutes ?? Math.Clamp(options.IdleMinutes, 1, 1440),
                LatestRun = PublicRun(latestRun)
            });
        });

        api.MapPut("/u9-material-full-sync/settings", async (
            UpdateU9MaterialFullSyncSettingsRequest request,
            HttpContext context,
            IPdmRepository repository,
            U9MaterialFullSyncService service,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken))
                throw new UnauthorizedAccessException("当前角色无权保存U9C料品自动对账设置。");
            if (!TimeOnly.TryParseExact(request.ScheduleTime, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var scheduleTime))
                throw new PdmRuleException("执行时间须为 00:00 至 23:59 的 24 小时制时间。");

            var saved = await service.SaveSettingsAsync(new(request.AutoSyncEnabled, scheduleTime,
                request.SyncIntervalHours, request.ReferencePageSize, request.DetailBatchSize, request.CategoryCodes), actor, cancellationToken);
            return Results.Ok(MapMaterialFullSyncSettings(saved));
        });

        api.MapPost("/u9-material-full-sync/run", async (
            HttpContext context,
            IPdmRepository repository,
            U9MaterialFullSyncService service,
            U9MaterialFullSyncCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken))
                throw new UnauthorizedAccessException("当前角色无权执行U9C料品全量同步。");
            var settings = await service.GetSettingsAsync(cancellationToken);
            U9MaterialFullSyncService.RequireScope(settings);
            if (!coordinator.TryStart(actor, "Manual", settings))
                return Results.Conflict(new { Message = "已有U9C料品全量同步正在运行，请刷新状态查看进度。" });
            return Results.Accepted("/api/u9-material-full-sync/status", new { Message = "U9C料品全量同步已在后台启动。" });
        });

        api.MapPost("/u9-material-full-sync/by-code", async (U9MaterialCodeSyncRequest request, HttpContext context,
            IPdmRepository repository, U9MaterialFullSyncCoordinator coordinator, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken))
                throw new UnauthorizedAccessException("当前角色无权按料号同步U9C料品。");
            var result = await coordinator.SynchronizeCodesAsync(request.MaterialCodes, actor, cancellationToken);
            return result is null ? Results.Conflict(new { Message = "已有U9C料品同步正在运行，请稍后重试。" }) : Results.Ok(result);
        });

        api.MapPut("/u9-material-integration", async (UpdateU9MaterialIntegrationRequest request, HttpContext context, MaterialService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.UpdateIntegrationSettingsAsync(new(
                request.BaseUrl,
                request.EnterpriseCode,
                request.OrganizationCode,
                request.UserCode,
                request.ClientId,
                request.ClientSecret,
                request.ItemCreatePath,
                request.ItemQueryPath,
                request.WriteEnabled,
                request.ItemModifyPath,
                request.ItemDeletePath,
                request.UnitCodeMappings,
                request.CustomerQueryPath,
                request.BomCreatePath,
                request.BomQueryPath,
                request.BomModifyPath,
                request.BomDeletePath,
                request.BomBatchUnapprovePath,
                request.BomBipQueryPagePath), actor, role, cancellationToken));
        });

        api.MapPost("/u9-material-integration/test", async (HttpContext context, U9MaterialIntegrationService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.TestConnectionAsync(actor, role, cancellationToken));
        });

        api.MapGet("/u9-material-query/{materialCode}", async (string materialCode, HttpContext context, U9MaterialIntegrationService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.QueryByCodeAsync(materialCode, actor, role, cancellationToken));
        });

        api.MapPost("/u9-material-sample/preview", async (U9MaterialSampleRequest request, HttpContext context, U9MaterialIntegrationService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.PreviewSampleAsync(request.CategoryCodes, request.LimitPerCategory, actor, role, cancellationToken));
        });

        api.MapPost("/u9-material-sample/import", async (U9MaterialSampleRequest request, HttpContext context, U9MaterialIntegrationService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var result = await service.ImportSampleAsync(request.CategoryCodes, request.LimitPerCategory, actor, role, cancellationToken);
            return Results.Ok(new
            {
                result.Preview,
                result.CreatedCount,
                result.RefreshedCount,
                result.SkippedCount,
                Materials = result.Materials.Select(MapMaterial),
                result.ImportedAt
            });
        });
    }

    private static SaveMaterialCommand ToCommand(SaveMaterialRequest request) => new(
        request.MaterialCode,
        request.Name,
        Parse<MaterialKind>(request.Kind, "PLM物料分类"),
        Parse<MaterialSupplyMode>(request.SupplyMode, "供给方式"),
        request.UnitCode,
        request.Specification,
        request.Material,
        request.Remark,
        request.Brand,
        request.SurfaceTreatment,
        request.Weight,
        request.WeightUnit,
        request.ExpectedRowVersion,
        request.CategoryCode,
        request.PurchaseLink,
        request.SelectionAdvice,
        request.ReferencePrice,
        request.Model3DLink,
        request.DocumentLink,
        request.IsRecommended);

    private static void ValidateMaterialImportFile(IFormFile file)
    {
        if (file.Length == 0) throw new PdmRuleException("请选择包含料品数据的Excel文件。");
        if (file.Length > 10 * 1024 * 1024) throw new PdmRuleException("Excel文件不能超过10MB。");
        if (!string.Equals(Path.GetExtension(file.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("只支持.xlsx格式的料品导入文件。");
    }

    private static IReadOnlyList<MaterialImportRowCommand> ReadMaterialImportWorkbook(Stream input)
    {
        try { return MaterialImportWorkbook.Read(input); }
        catch (PdmRuleException) { throw; }
        catch (Exception error) when (error is InvalidDataException or IOException or System.Xml.XmlException)
        {
            throw new PdmRuleException("Excel文件损坏或格式不正确，请重新下载模板后填写。");
        }
    }

    private static SaveMaterialCategoryCommand ToCommand(SaveMaterialCategoryRequest request) => new(
        request.Code,
        request.Name,
        request.ParentCode,
        request.U9CategoryId,
        string.IsNullOrWhiteSpace(request.PdmKind) ? null : Parse<MaterialKind>(request.PdmKind, "PLM业务分类"),
        Parse<MaterialSupplyMode>(request.DefaultSupplyMode, "默认供给方式"),
        request.AllowCreate,
        request.IsVisible,
        request.IsActive,
        request.NumberPrefix,
        request.SequenceLength,
        request.CounterScope,
        request.SortOrder,
        request.ExpectedRowVersion);

    internal static object MapMaterial(PdmMaterial material) => new
    {
        material.Id,
        material.MaterialCode,
        material.Name,
        Kind = material.Kind.ToString(),
        SupplyMode = material.SupplyMode.ToString(),
        material.UnitCode,
        material.Specification,
        material.Material,
        material.Remark,
        Brand = material.DisplayBrand ?? MaterialBrandService.CanonicalText(material.Brand),
        material.SurfaceTreatment,
        material.Weight,
        material.WeightUnit,
        material.PurchaseLink,
        material.SelectionAdvice,
        material.ReferencePrice,
        material.Model3DLink,
        material.DocumentLink,
        material.IsRecommended,
        material.SourceBomItemId,
        ApprovalStatus = material.ApprovalStatus.ToString(),
        material.ApprovedBy,
        material.ApprovedAt,
        material.U9CategoryCode,
        material.U9ItemId,
        material.U9ItemCode,
        SyncStatus = material.SyncStatus.ToString(),
        material.CreatedBy,
        material.CreatedAt,
        material.UpdatedBy,
        material.UpdatedAt,
        material.RowVersion,
        material.CategoryCode,
        material.IsArchived,
        material.ArchivedBy,
        material.ArchivedAt,
        material.U9SyncConfirmed,
        SourceSystem = material.SourceSystem.ToString(),
        MasterOwner = material.MasterOwner.ToString(),
        material.LastU9SyncedAt,
        material.U9ReconciliationMessage,
        material.U9ReconciledAt,
        material.U9IsEffective,
        material.ReferenceCount,
        material.Model3DAttachmentCount,
        material.DocumentAttachmentCount,
        material.Drawing2DAttachmentCount,
        material.EnabledDrawing2DVersion,
        material.EnabledModel3DVersion,
        material.CoverImageAttachmentId
    };

    internal static object MapAttachment(MaterialAttachment attachment) => new
    {
        attachment.Id,
        attachment.MaterialId,
        Kind = attachment.Kind.ToString(),
        attachment.OriginalFileName,
        attachment.FileLength,
        attachment.Sha256,
        attachment.UploadedBy,
        attachment.UploadedAt,
        attachment.VersionNumber,
        attachment.IsEnabled,
        attachment.EnabledBy,
        attachment.EnabledAt
    };

    private static object MapAttachmentUploadSession(MaterialAttachmentUploadSession session) => new
    {
        session.Id,
        session.MaterialId,
        Kind = session.Kind.ToString(),
        session.FileName,
        session.TotalLength,
        session.ChunkSize,
        session.ReceivedLength,
        session.ExpiresAt
    };

    private static object MapCategory(MaterialCategory category) => new
    {
        category.Code,
        category.Name,
        category.ParentCode,
        category.U9CategoryId,
        PdmKind = category.PdmKind?.ToString(),
        DefaultSupplyMode = category.DefaultSupplyMode.ToString(),
        category.AllowCreate,
        category.IsVisible,
        category.IsActive,
        category.NumberPrefix,
        category.SequenceLength,
        category.CounterScope,
        category.SortOrder,
        category.UpdatedBy,
        category.UpdatedAt,
        category.RowVersion,
        category.CurrentSequence
    };

    private static object MapRule(MaterialCategoryRule rule) => new
    {
        PdmKind = rule.PdmKind.ToString(),
        rule.U9CategoryCode,
        rule.U9CategoryName,
        DefaultSupplyMode = rule.DefaultSupplyMode.ToString(),
        rule.IsEnabled,
        rule.UpdatedBy,
        rule.UpdatedAt
    };

    private static object MapTask(MaterialSyncTask task) => new
    {
        task.Id,
        task.MaterialId,
        Operation = task.Operation.ToString(),
        Status = task.Status.ToString(),
        task.CorrelationId,
        task.PayloadJson,
        task.PayloadSha256,
        task.AttemptCount,
        task.NextAttemptAt,
        task.LastError,
        task.ResponsePreview,
        task.U9ItemId,
        task.U9ItemCode,
        task.MaterialCode,
        MaterialKind = task.MaterialKind?.ToString(),
        task.MaterialName,
        task.Specification,
        task.Brand,
        task.Remark,
        task.CategoryCode,
        task.ProjectId,
        task.ProjectCode,
        task.ProjectName,
        BomHeaderKind = task.BomHeaderKind?.ToString(),
        task.RequestedBy,
        task.RequestedAt,
        task.CompletedBy,
        task.CreatedAt,
        task.UpdatedAt
    };

    private static object MapSyncBatch(MaterialSyncBatch batch) => new
    {
        batch.Id,
        Status = batch.Status.ToString(),
        batch.RequestedBy,
        RequestedRole = batch.RequestedRole.ToString(),
        batch.TotalCount,
        batch.CompletedCount,
        batch.SucceededCount,
        batch.WaitingCount,
        batch.FailedCount,
        batch.CurrentTaskId,
        batch.CurrentMaterialCode,
        batch.LastError,
        batch.CreatedAt,
        batch.StartedAt,
        batch.CompletedAt,
        Items = batch.Items.Select(item => new
        {
            item.Id,
            item.BatchId,
            item.TaskId,
            item.Ordinal,
            Status = item.Status.ToString(),
            item.Message,
            item.StartedAt,
            item.CompletedAt
        })
    };

    private static object MapApplication(MaterialCodeApplication application) => new
    {
        application.Id,
        application.ProjectId,
        application.BomItemId,
        BomHeaderKind = application.BomHeaderKind?.ToString(),
        ApplicationType = application.BomHeaderKind is null ? "StandardBomItem" : "BomHeader",
        SourceBomKind = application.RequestSnapshot?.Kind,
        Status = application.Status.ToString(),
        application.RequestedBy,
        application.RequestedAt,
        application.DecidedBy,
        application.DecidedAt,
        application.DecisionComment,
        application.MaterialId,
        application.MaterialCode,
        application.RowVersion,
        application.BomItemName,
        application.ApplicationName,
        application.ProjectCode,
        application.ProjectName,
        application.CategoryCode,
        application.RequestedMaterialCode,
        application.Specification,
        application.Brand,
        application.Remark,
        WorkflowState = application.WorkflowState.ToString(),
        application.SyncTaskId,
        SyncStatus = application.SyncStatus?.ToString(),
        application.SyncError,
        application.WorkflowMessage,
        application.ApprovalWorkflow,
        application.CanDecide,
        application.CanEmergencyDecide
    };

    private static object MapResolution(MaterialCodeResolution resolution) => new
    {
        resolution.BomItemId,
        Status = resolution.Status.ToString(),
        Material = resolution.Material is null ? null : MapMaterial(resolution.Material),
        Candidates = resolution.Candidates.Select(MapMaterial),
        Application = resolution.Application is null ? null : MapApplication(resolution.Application),
        resolution.Issues,
        resolution.HasArchivedDuplicate
    };

    private static T Parse<T>(string value, string field) where T : struct, Enum =>
        Enum.TryParse<T>(value, true, out var result) ? result : throw new PdmRuleException($"{field}取值无效：{value}。");

    public sealed record UpdateU9MaterialFullSyncSettingsRequest(
        bool AutoSyncEnabled, string ScheduleTime, int SyncIntervalHours, int ReferencePageSize, int DetailBatchSize,
        IReadOnlyList<string>? CategoryCodes = null);

    private static object MapMaterialFullSyncSettings(U9MaterialFullSyncSettings settings) => new
    {
        settings.AutoSyncEnabled,
        ScheduleTime = settings.ScheduleTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
        settings.SyncIntervalHours,
        settings.ReferencePageSize,
        settings.DetailBatchSize,
        settings.CategoryCodes
    };

    private static (string Actor, UserRole Role) CurrentUser(ClaimsPrincipal principal)
    {
        var actor = principal.Identity?.Name ?? throw new UnauthorizedAccessException("登录信息无效。 ");
        var roleValue = principal.FindFirstValue(ClaimTypes.Role) ?? throw new UnauthorizedAccessException("角色信息无效。 ");
        return (actor, Enum.Parse<UserRole>(roleValue));
    }
}
