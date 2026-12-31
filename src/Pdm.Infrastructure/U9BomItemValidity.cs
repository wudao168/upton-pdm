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
        foreach (var batch in itemCodes.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(U9MaterialFullSyncSettings.MaximumDetailBatchSize))
        {
            var expected = batch.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var payload = JsonSerializer.Serialize(new
            {
                PageIndex = 1, PageSize = batch.Length + 1,
                EntityFullName = "UFIDA.U9.CBO.SCM.Item.ItemMaster",
                ReturnFields = new[] { "Code", "Org.Code", "Effective.IsEffective", "Effective.EffectiveDate", "Effective.DisableDate" },
                Filters = new object[]
                {
                    new { Field = "Org.Code", Operator = "eq", Value = organizationCode },
                    new { Logic = "or", Filters = batch.Select(code => new { Field = "Code", Operator = "eq", Value = code }) }
                }
            });
            using var response = await ReadCommonEntityPageAsync(baseUrl, token, payload, ct);
            if (!response.IsSuccessStatusCode)
                throw new PdmRuleException($"U9C 料品有效期查询失败（HTTP {(int)response.StatusCode}），请检查接口连接。");
            using var document = ParseJson(await response.Content.ReadAsStringAsync(ct), "U9C 料品有效期返回格式异常，请核对接口。");
            var root = document.RootElement;
            if (ReadInt(root, "ResCode") != 0 || ReadBool(root, "Success") == false || ReadInt(root, "TotalCount") > batch.Length)
                throw new PdmRuleException("U9C 料品有效期查询失败或返回多余记录，请检查组织及料号。");
            foreach (var row in ReadDataRows(root))
            {
                string? Field(string path) => (EntityText(row, path) ?? ReadString(row, path))?.Trim();
                var code = Field("Code");
                if (string.IsNullOrWhiteSpace(code) || !expected.Remove(code)
                    || !string.Equals(Field("Org.Code"), organizationCode, StringComparison.OrdinalIgnoreCase))
                    throw new PdmRuleException("U9C 料品有效期返回了重复料号、未知料号或其他组织的记录，已停止同步。");
                var active = Field("Effective.IsEffective");
                if (active != "1" && !string.Equals(active, "true", StringComparison.OrdinalIgnoreCase))
                    throw new PdmRuleException($"料号 {code} 在 U9C 未启用或状态不明，请核对料品主档。");
                var start = Boundary(Field("Effective.EffectiveDate"), code, true);
                var end = Boundary(Field("Effective.DisableDate"), code, false);
                if (end < start)
                    throw new PdmRuleException($"料号 {code} 的 U9C 生失效日期无效，请核对料品主档。");
                result.Add(code, new(start, end));
            }
            if (expected.Count > 0)
                throw new PdmRuleException($"U9C 组织 {organizationCode} 未返回料号 {expected.First()} 的有效期，请核对料品主档。");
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
