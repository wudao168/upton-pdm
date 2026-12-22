using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record StandardLibrarySpreadsheetRow(
    int Line, string Category, string Name, string MaterialCode, string Model, string Brand,
    string Remark, string SelectionAdvice, string? FileError = null);

public sealed record StandardLibrarySpreadsheetResultRow(
    StandardLibrarySpreadsheetRow Input, string Status, string Message);

public sealed record StandardLibrarySpreadsheetPreview(
    Guid Id, IReadOnlyList<StandardLibrarySpreadsheetResultRow> Rows);

public sealed record StandardLibrarySpreadsheetUpdate(
    PdmMaterial Material, StandardLibraryCategory? Category, string? Remark, string? SelectionAdvice,
    string Actor, DateTimeOffset At, bool CreateMaster);

public static class StandardLibrarySpreadsheetRules
{
    public const int MaxRows = 200;

    public static void RequireEligible(PdmMaterial material)
    {
        if (material.IsArchived || material.ApprovalStatus != MaterialApprovalStatus.Approved || !material.U9SyncConfirmed
            || material.U9IsEffective == false
            || StockedMaterialPolicy.ManagementOnlyCategory(material.CategoryCode ?? material.U9CategoryCode))
            throw new PdmRuleException("该料品尚未满足标准库入库条件，请核对料品状态和分类。");
    }
}
