using System.Security.Cryptography;
using System.Text;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class QualityReviewService
{
    private const string InspectionSource = "ProcessInspection";

    public async Task RequireInspectionIssueAsync(Guid projectId, string actor, CancellationToken ct)
        => await InspectionTargetAsync(projectId, actor, ct);

    private async Task<AuthorizationPolicy.Context> InspectionTargetAsync(Guid projectId, string actor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tenant = TenantContext.Current;
        if (tenant is null || !Same(tenant.Username, actor))
            throw new UnauthorizedAccessException("请用当前本人账号提交检验结果。");
        var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        if (grant is null || grant.Resource.Project.OrganizationId != tenant.CompanyId
            || !grant.Allows(PermissionCodes.ProjectContentView) || !grant.Allows(ProcessInspectionPermissions.ReportIssue)
            || !await NotificationRecipientPolicy.InBusinessCompanyAsync(repository, grant.Resource.User, tenant.CompanyId, ct))
            throw new UnauthorizedAccessException("当前账号没有在此项目通过检验登记质量问题的权限，请联系授权人员在权限中心配置。");
        return grant.Resource;
    }

    // 仅由检验服务根据已保存的本人不合格记录生成。复检沿用原关联，不代替质量问题的验证或关闭。
    public async Task<Guid> EnsureInspectionIssueAsync(Guid projectId, Guid inspectionId, string description,
        string actor, CancellationToken ct)
    {
        var context = await InspectionTargetAsync(projectId, actor, ct);
        Id(inspectionId);
        if (string.IsNullOrWhiteSpace(description)) throw new PdmRuleException("请补充检验不合格原因。");
        description = description.Trim();
        const string more = "…（完整记录见过程检验）";
        if (description.Length > 2000)
        {
            var end = 2000 - more.Length;
            if (char.IsHighSurrogate(description[end - 1])) end--;
            description = description[..end] + more;
        }

        var company = context.Project.OrganizationId!.Value;
        var key = $"{InspectionSource}/{company:N}/{projectId:N}/{inspectionId:N}";
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
        var now = clock.GetUtcNow();
        var issue = new OplIssue(id, context.Root.Id, 0, description, "普通", "待处理", "", null, "",
            actor, now, null, actor, now, 0, [], InspectionSource, inspectionId.ToString("D"),
            projectId == context.Root.Id ? null : projectId);
        var profile = new QualityIssueProfile(id, "质量", "", "普通", Today, null, null, null,
            "", "", "", "未验证", "", [], actor, now);

        // 台账由全公司共享。仅在乐观锁冲突时重新读取，绝不覆盖其他检验或已人工处理的问题。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var catalog = await store.ReadAsync(company, ct);
            if (catalog.Profiles.Any(p => p.IssueId == id))
            {
                var existing = (await issues.ListAsync(issue.ProjectId, ct)).SingleOrDefault(i => i.Id == id);
                if (existing?.Source != InspectionSource || existing.ExternalId != issue.ExternalId
                    || existing.RelatedProjectId != issue.RelatedProjectId || !Same(existing.CreatedBy, actor))
                    throw new PdmConflictException("原检验问题关联已变化，请刷新后核对检验记录。");
                return id;
            }
            if (!await store.SaveWithInspectionIssueAsync(catalog with { Profiles = [.. catalog.Profiles, profile] },
                    issues, issue, ct)) continue;
            await repository.AppendAuditAsync(new(Guid.NewGuid(), now, actor, "quality.inspection.issue.create",
                nameof(OplIssue), id.ToString(), $"过程检验 {inspectionId:D} 已关联质量问题"), ct);
            return id;
        }
        throw new PdmConflictException("质量台账正在更新，请使用原检验记录重试关联。");
    }
}
