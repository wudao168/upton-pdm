using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class U9OpenApiClient
{
    public async Task<U9MaterialCodePage> QueryCategoryMaterialCodesAsync(
        string baseUrl, string token, string organizationCode, string categoryCode,
        int pageOffset, int pageSize, CancellationToken cancellationToken)
    {
        // U9C 通用实体查询经实测按组织取数，从第 1 页开始。
        var payload = JsonSerializer.Serialize(new
        {
            EntityFullName = "UFIDA.U9.CBO.SCM.Item.ItemMaster",
            PageIndex = pageOffset + 1,
            PageSize = pageSize,
            ReturnFields = new[] { "ID", "Code", "Org.Code", "MainItemCategory.Code", "SysVersion", "ModifiedOn" },
            Filters = new[]
            {
                new { Field = "Org.Code", Operator = "eq", Value = organizationCode },
                new { Field = "MainItemCategory.Code", Operator = "eq", Value = categoryCode }
            }
        });
        using var response = await ReadCommonEntityPageAsync(baseUrl, token, payload, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new PdmRuleException($"U9C料品清单读取失败（HTTP {(int)response.StatusCode}），请检查测试连接后重试。");
        using var document = ParseJson(await response.Content.ReadAsStringAsync(cancellationToken), "U9C料品清单响应不是有效JSON。");
        var root = document.RootElement;
        var code = ReadInt(root, "ResCode") ?? throw new PdmRuleException("U9C料品清单响应缺少状态码。");
        if (code != 0) return new(code, ReadMessage(root), []);
        if (ReadBool(root, "Success") == false ||
            !TryGet(root, "Data", out var data) || data.ValueKind is not (JsonValueKind.Array or JsonValueKind.String) ||
            data.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(data.GetString()))
            throw new PdmRuleException("U9C料品清单未返回有效的明细集合，无法确认数量。");

        using var serialized = data.ValueKind == JsonValueKind.String
            ? ParseNestedJson(data.GetString()!, "U9C料品清单明细不是有效JSON。")
            : null;
        var rows = serialized is null ? data : serialized.RootElement;
        if (rows.ValueKind != JsonValueKind.Array)
            throw new PdmRuleException("U9C料品清单明细格式异常，无法确认数量。");
        var codes = new List<string>(rows.GetArrayLength());
        var versions = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.EnumerateArray())
        {
            var materialCode = EntityText(row, "Code")?.Trim();
            if (string.IsNullOrWhiteSpace(materialCode) || string.IsNullOrWhiteSpace(EntityText(row, "ID"))
                || !string.Equals(EntityText(row, "Org.Code"), organizationCode, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(EntityText(row, "MainItemCategory.Code"), categoryCode, StringComparison.OrdinalIgnoreCase))
                throw new PdmRuleException($"U9C料品清单第 {pageOffset + 1} 页返回了空料号或组织、主分类不一致的记录，已停止该分类对账。");
            codes.Add(materialCode);
            var version = EntityText(row, "SysVersion");
            if (!string.IsNullOrWhiteSpace(version))
                versions[materialCode] = $"{EntityText(row, "ID")}/{version}/{EntityText(row, "ModifiedOn")}";
        }
        return new(0, null, codes, ReadInt(root, "TotalCount"), versions);
    }
}
