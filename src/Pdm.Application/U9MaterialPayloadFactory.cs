using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class U9MaterialPayloadFactory
{
    // GetCommonReference 的首批页号是 0。取样、流水校准和全量对账共用此约定。
    public static string ReferencePayload(
        string organizationCode, string categoryCode, int pageSize, int pageIndex = 0, string? afterCode = null)
    {
        var filter = $"MainItemCategory.Code = '{categoryCode.Replace("'", "''", StringComparison.Ordinal)}'";
        if (afterCode is not null)
            filter += $" and Code > '{afterCode.Replace("'", "''", StringComparison.Ordinal)}'";
        return JsonSerializer.Serialize(new
        {
            ReferenceCode = "ItemMaster",
            ReferenceEntityFullName = "UFIDA.U9.CBO.SCM.Item.ItemMaster",
            ReferenceDefaultFilter = filter,
            Transclude = string.Empty,
            TargetOrgCode = organizationCode,
            PageIndex = pageIndex,
            PageSize = pageSize,
            Filter = string.Empty,
            FilterObjectXML = string.Empty
        });
    }

    /// <summary>
    /// PLM 建档的料品在 U9C 统一按 2020-01-01 生效：U9C 要求 BOM 生效日期不得早于单内料品的生效日期，
    /// 固定一个足够早的日期即可保证 BOM 内所有物料生效日期都早于 BOM 生效日期。
    /// </summary>
    public static readonly DateOnly MaterialEffectiveDate = new(2020, 1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    public static string CreatePayload(
        PdmMaterial material,
        MaterialCategoryRule rule,
        string organizationCode,
        string correlationId,
        string? u9UnitCode = null,
        ProjectBomHeaderKind? bomHeaderKind = null)
    {
        var unit = Archive(u9UnitCode ?? material.UnitCode);
        var data = new Dictionary<string, object?>
        {
            ["OtherID"] = correlationId,
            ["Code"] = material.MaterialCode,
            ["Code1"] = material.MaterialCode,
            ["Name"] = material.Name,
            ["SPECS"] = material.Specification,
            ["Description"] = Clean(material.Remark),
            ["MainItemCategory"] = Archive(rule.U9CategoryCode),
            ["Org"] = Archive(organizationCode),
            ["ItemFormAttribute"] = material.SupplyMode switch
            {
                MaterialSupplyMode.Purchase => 9,
                MaterialSupplyMode.Manufacture => 10,
                MaterialSupplyMode.Outsource => 4,
                _ => throw new PdmRuleException("PLM供给方式无法映射到U9C料品形态属性。")
            },
            ["ConverRatioRule"] = 0,
            ["InventoryUOM"] = unit,
            ["InventorySecondUOM"] = unit,
            ["PurchaseUOM"] = unit,
            ["SalesUOM"] = unit,
            ["ManufactureUOM"] = unit,
            ["MaterialOutUOM"] = unit,
            ["PriceUOM"] = unit,
            ["CostUOM"] = unit,
            ["Weight"] = material.Weight,
            ["WeightUom"] = material.Weight is null || string.IsNullOrWhiteSpace(material.WeightUnit)
                ? null
                : Archive(material.WeightUnit),
            ["DescFlexField"] = BuildDescFlexField(material),
            ["IsDualUOM"] = false,
            ["IsMultyUOM"] = false,
            ["IsDualQuantity"] = false,
            ["IsVarRatio"] = true,
            ["IsInventoryEnable"] = true,
            ["IsPurchaseEnable"] = material.SupplyMode == MaterialSupplyMode.Purchase,
            ["IsSalesEnable"] = true,
            ["IsBuildEnable"] = material.SupplyMode != MaterialSupplyMode.Purchase,
            ["IsOutsideOperationEnable"] = material.SupplyMode == MaterialSupplyMode.Outsource,
            ["IsMRPEnable"] = true,
            ["InventoryInfo"] = new Dictionary<string, object?>
            {
                ["InventoryPlanningMethod"] = 4,
                ["PurchaseControlMode"] = 0,
                ["TurnOverRate"] = 1,
                ["ReserveMode"] = -1,
                ["SupplyMethod"] = -1
            },
            ["MrpInfo"] = new Dictionary<string, object?>
            {
                ["MRPPlanningType"] = 1
            },
            ["IsBOMEnable"] = true,
            ["Effective"] = new Dictionary<string, object?>
            {
                ["IsEffective"] = "true",
                ["EffectiveDate"] = MaterialEffectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }
        };
        U9MaterialCreationRules.Apply(data, material, rule.U9CategoryCode, organizationCode, bomHeaderKind);
        var nonNullData = data
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        return JsonSerializer.Serialize(new[] { nonNullData }, JsonOptions);
    }

    public static string QueryPayload(string materialCode, string correlationId) =>
        JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object?>
            {
                ["ItemMaster"] = Archive(materialCode),
                ["OtherID"] = correlationId
            }
        }, JsonOptions);

    public static string QueryPayload(IReadOnlyList<string> materialCodes, string correlationId) =>
        JsonSerializer.Serialize(materialCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select((code, index) => new Dictionary<string, object?>
            {
                ["ItemMaster"] = Archive(code.Trim()),
                ["OtherID"] = $"{correlationId}-{index + 1}"
            })
            .ToArray(), JsonOptions);

    public static string DeletePayload(PdmMaterial material, U9ItemReference item, string correlationId)
    {
        var data = new Dictionary<string, object?>
        {
            ["Code"] = material.MaterialCode,
            ["ID"] = long.TryParse(item.U9ItemId, out var itemId) ? itemId : null,
            ["OtherID"] = correlationId
        };
        return JsonSerializer.Serialize(new[]
        {
            data.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value)
        }, JsonOptions);
    }

    public static string UomQueryPayload(string unitCode, string correlationId) =>
        JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object?>
            {
                ["Code"] = unitCode.Trim(),
                ["OtherID"] = correlationId
            }
        }, JsonOptions);

    public static string ModifyPayload(PdmMaterial material, string correlationId, string? u9UnitCode = null, PdmMaterial? previous = null, bool synchronizeAvailability = false)
    {
        var attributes = new List<Dictionary<string, object?>>
        {
            Attribute("Name", material.Name),
            Attribute("SPECS", material.Specification ?? string.Empty),
            Attribute("Description", Clean(material.Remark) ?? string.Empty),
            EntityAttribute("MainItemCategory", material.CategoryCode ?? material.U9CategoryCode ?? string.Empty),
            EntityAttribute("InventoryUOM", u9UnitCode ?? material.UnitCode),
            Attribute($"DescFlexField.{U9MaterialContract.PurchaseLinkPublicSegment}", Clean(material.PurchaseLink) ?? string.Empty),
            Attribute($"DescFlexField.{U9MaterialContract.BrandPublicSegment}", Clean(material.Brand) ?? string.Empty),
            Attribute($"DescFlexField.{U9MaterialContract.MaterialPrivateSegment}", Clean(material.Material) ?? string.Empty),
            Attribute($"DescFlexField.{U9MaterialContract.SurfaceTreatmentPrivateSegment}", Clean(material.SurfaceTreatment) ?? string.Empty)
        };
        if (material.Weight is not null) attributes.Add(Attribute("Weight", material.Weight.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        else if (previous?.Weight is not null) attributes.Add(Attribute("Weight", "0"));
        if (previous is not null)
        {
            using var oldPayload = JsonDocument.Parse(ModifyPayload(previous, correlationId, ResolveUnitCode(previous.UnitCode)));
            var oldAttributes = oldPayload.RootElement[0].GetProperty("Attributes").EnumerateArray()
                .ToDictionary(item => item.GetProperty("AttributeName").GetString()!, item => item);
            attributes.RemoveAll(item => oldAttributes.TryGetValue((string)item["AttributeName"]!, out var oldValue)
                && JsonElement.DeepEquals(oldValue, JsonSerializer.SerializeToElement(item, JsonOptions)));
        }
        if (synchronizeAvailability) attributes.Add(Attribute("Effective.IsEffective", material.IsArchived ? "false" : "true"));
        return JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object?>
            {
                ["Code"] = material.MaterialCode,
                ["OtherID"] = correlationId,
                ["Attributes"] = attributes
            }
        }, JsonOptions);
    }

    public static string AvailabilityPayload(string materialCode, bool enabled, string correlationId) => JsonSerializer.Serialize(new[]
    {
        new Dictionary<string,object?>
        {
            ["Code"]=materialCode,["OtherID"]=correlationId,
            ["Attributes"]=new[]{Attribute("Effective.IsEffective", enabled ? "true" : "false")}
        }
    },JsonOptions);

    public static string ResolveUnitCode(string pdmUnitCode) => U9UnitCatalog.Normalize(pdmUnitCode);

    private static Dictionary<string, object?> Archive(string code) => new() { ["Code"] = code.Trim() };

    private static Dictionary<string, object?> Attribute(string name, string value) => new()
    {
        ["AttributeName"] = name,
        ["AttributeValue"] = value
    };

    private static Dictionary<string, object?> EntityAttribute(string name, string code) => new()
    {
        ["AttributeName"] = name,
        ["EntityValue"] = Archive(code)
    };

    private static Dictionary<string, object?>? BuildDescFlexField(PdmMaterial material)
    {
        var fields = new Dictionary<string, object?>
        {
            [U9MaterialContract.PurchaseLinkPublicSegment] = Clean(material.PurchaseLink),
            [U9MaterialContract.BrandPublicSegment] = Clean(material.Brand),
            [U9MaterialContract.MaterialPrivateSegment] = Clean(material.Material),
            [U9MaterialContract.SurfaceTreatmentPrivateSegment] = Clean(material.SurfaceTreatment)
        };
        var nonNullFields = fields
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        return nonNullFields.Count == 0 ? null : nonNullFields;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
