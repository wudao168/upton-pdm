using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// 仅将恢复判断所需的身份和映射保存在内部后续任务中。正式回执只附加可显示的提示。
public sealed record ArchiveBomUnitWait(Guid SnapshotId, string SnapshotSha256, Guid SourceDocumentId,
    Guid SourceVersionId, string SourceRevision, string Configuration, string UnitProperty, int RuleVersion, string Message)
{
    public string SourceSha256 { get; init; } = "";
    public string CurrentRevision { get; init; } = "";

    public bool Matches(Guid snapshotId, string snapshotSha256, string unitProperty, Guid versionId,
        string sourceRevision, string sourceSha256, string currentRevision) =>
        RuleVersion == U9UnitCatalog.BomUnitRuleVersion && SnapshotId == snapshotId
        && SnapshotSha256 == snapshotSha256 && UnitProperty == unitProperty
        && SourceVersionId == versionId && SourceRevision == sourceRevision
        && SourceSha256 == sourceSha256 && CurrentRevision == currentRevision;

    public static ArchiveBomUnitWait Create(CadReferenceSnapshot snapshot, PdmDocument document,
        BomSourceVersionProperties version, string configuration, string property, string value)
    {
        // 回执中只显示文件名、修订及可显示的配置名。单位原值仅提示短数字，不带路径或任意多行属性。
        static string DisplayName(string name) => name.Length is > 0 and <= 255
            && !name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '<' or '>') ? name : "";
        var file = DisplayName(Path.GetFileName(document.FileName.Replace('\\', '/')));
        var label = string.IsNullOrWhiteSpace(file) ? "来源图档" : $"图档“{file}”";
        var config = DisplayName(configuration);
        var detail = string.IsNullOrWhiteSpace(config) ? "" : $"，配置“{config}”";
        var hint = value.Length is > 0 and <= 16 && value.All(char.IsAsciiDigit) ? $"“{value}”" : "";
        return new(snapshot.SnapshotId, snapshot.Sha256, document.Id, version.VersionId, version.Revision.Display,
            config, property, U9UnitCatalog.BomUnitRuleVersion,
            $"{label}（修订 {version.Revision.Display}{detail}）的计量单位{hint}待核实，已保留原工作 BOM。请核对单位属性及映射，使用有效的 U9C 单位后重新存档或更新映射。")
            { SourceSha256 = version.Sha256, CurrentRevision = document.Revision.Display };
    }
}

public sealed class ArchiveBomUnitException(ArchiveBomUnitWait wait) : PdmRuleException(wait.Message)
{
    public ArchiveBomUnitWait Wait { get; } = wait;
}
