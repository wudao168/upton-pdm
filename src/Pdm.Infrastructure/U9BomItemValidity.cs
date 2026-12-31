using System.Globalization;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class U9OpenApiClient
{
    public async Task<IReadOnlyDictionary<string, U9BomItemValidity>> QueryBomItemValidityAsync(
        string baseUrl, string token, string organizationCode, IReadOnlyList<string> itemCodes, CancellationToken ct)
    {
        var result = new Dictionary<string, U9BomItemValidity>(StringComparer.OrdinalIgnoreCase);
        // 通用实体查询将 in 的值按逗号拆分，含逗号的料号须单独精确查询。
        var batches = itemCodes.Distinct(StringComparer.OrdinalIgnoreCase)
            .GroupBy(code => code.Contains(','))
            .SelectMany(group => group.Chunk(group.Key ? 1 : U9MaterialFullSyncSettings.MaximumDetailBatchSize));
        foreach (var batch in batches)
        {
            var expected = batch.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var payload = JsonSerializer.Serialize(new
            {
                PageIndex = 1, PageSize = batch.Length + 1,
                EntityFullName = "UFIDA.U9.CBO.SCM.Item.ItemMaster",
                ReturnFields = new[] { "Code", "Org.Code", "Effective.IsEffective", "Effective.EffectiveDate", "Effective.DisableDate" },
                // 与历史 BOM 查询相同，两个条件平级。U9C 会忽略与组织条件并列的嵌套 OR 组。
                Filters = new[]
                {
                    new { Field = "Org.Code", Operator = "eq", Value = organizationCode },
                    new { Field = "Code", Operator = batch.Length == 1 ? "eq" : "in", Value = string.Join(',', batch) }
                }
            });
            using var response = await ReadCommonEntityPageAsync(baseUrl, token, payload, ct);
            if (!response.IsSuccessStatusCode)
                throw new PdmRuleException($"U9C 料品有效期查询失败（HTTP {(int)response.StatusCode}），请检查接口连接。");
            using var document = ParseJson(await response.Content.ReadAsStringAsync(ct), "U9C 料品有效期返回格式异常，请核对接口。");
            var root = document.RootElement;
            if (ReadInt(root, "ResCode") != 0 || ReadBool(root, "Success") == false)
                throw new PdmRuleException($"U9C 组织 {organizationCode} 的料品有效期查询失败，请检查接口设置。");
            foreach (var row in ReadDataRows(root))
            {
                string? Field(string path) => (EntityText(row, path) ?? ReadString(row, path))?.Trim();
                var code = Field("Code");
                if (string.IsNullOrWhiteSpace(code))
                    throw new PdmRuleException("U9C 料品有效期记录缺少料号，已停止同步，请检查接口返回字段。");
                if (!string.Equals(Field("Org.Code"), organizationCode, StringComparison.OrdinalIgnoreCase))
                    throw new PdmRuleException($"U9C 料品有效期记录的组织缺失或与组织 {organizationCode} 不符，已停止同步，请核对组织设置。");
                if (!expected.Remove(code))
                {
                    if (batch.Contains(code, StringComparer.OrdinalIgnoreCase))
                        throw new PdmRuleException($"U9C 组织 {organizationCode} 重复返回料号 {code} 的有效期，已停止同步，请核对料品主档。");
                    throw new PdmRuleException($"U9C 组织 {organizationCode} 返回了本批查询范围外的料号，已停止同步，请检查料号筛选条件。");
                }
                var active = Field("Effective.IsEffective");
                if (active != "1" && !string.Equals(active, "true", StringComparison.OrdinalIgnoreCase))
                    throw new PdmRuleException($"料号 {code} 在 U9C 未启用或状态不明，请核对料品主档。");
                var start = Boundary(Field("Effective.EffectiveDate"), code, true);
                var end = Boundary(Field("Effective.DisableDate"), code, false);
                if (end < start)
                    throw new PdmRuleException($"料号 {code} 的 U9C 生失效日期无效，请核对料品主档。");
                result.Add(code, new(start, end));
            }
            if (ReadInt(root, "TotalCount") > batch.Length)
                throw new PdmRuleException($"U9C 组织 {organizationCode} 返回的料品总数超过本批 {batch.Length} 个料号，已停止同步，请核对查询结果。");
            if (expected.Count > 0)
                throw new PdmRuleException($"U9C 组织 {organizationCode} 未返回料号 {string.Join("、", expected.Take(3))}{(expected.Count > 3 ? $" 等 {expected.Count} 项" : "")} 的有效期，已停止同步，请核对料品主档。");
        }
        return result;

        // U9C 的 BOM 接口只传日期，不能把当天稍晚才生效的料品提前到零点。
        static DateOnly Boundary(string? value, string code, bool start)
        {
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var timestamp))
                throw new PdmRuleException($"料号 {code} 的 U9C {(start ? "生效" : "失效")}日期缺失或无效，请核对料品主档。");
            var date = DateOnly.FromDateTime(timestamp.DateTime);
            if (!start || timestamp.TimeOfDay == TimeSpan.Zero) return date;
            if (date == DateOnly.MaxValue) throw new PdmRuleException($"料号 {code} 没有可用的 BOM 生效日期。");
            return date.AddDays(1);
        }
    }
}
