using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed record FreshServerStorageDefaults(string VaultRoot, string ReleaseRoot, string MaterialAttachmentRoot,
    string StandardStructureRoot, ServerStorageSettings Settings)
{
    public static FreshServerStorageDefaults Create(string? businessRoot, string? backupRoot, string commonApplicationData)
    {
        if (string.IsNullOrWhiteSpace(businessRoot)) throw new PdmRuleException("请选择本次首装的业务存储目录。");
        var business = StorageLocationPolicy.Normalize(businessRoot);
        var machine = StorageLocationPolicy.Normalize(Path.Combine(StorageLocationPolicy.Normalize(commonApplicationData), "UPTON-PLM"));
        if (ContainsPublicWebDirectory(business) || ContainsPublicWebDirectory(machine))
            throw new PdmRuleException("服务器工作和业务存储目录不能放在公开网页目录中。");
        if (Overlaps(business, machine))
            throw new PdmRuleException("业务存储目录和服务器工作目录必须分别设置，不能相同或互相包含。");

        var vault = Path.Combine(business, "Vault");
        var defaults = new FreshServerStorageDefaults(vault, Path.Combine(business, "Release"),
            Path.Combine(business, "MaterialAttachments"), Path.Combine(business, "StandardStructures"), new()
            {
                ProjectFileRoot = vault,
                OplAttachmentRoot = vault,
                LegacyOplAttachmentRoot = vault,
                ProgramTemplateRoot = Path.Combine(business, "ProgramTemplates"),
                UploadTempRoot = Path.Combine(machine, "Work", "Uploads"),
                BrowserCadArchiveRoot = Path.Combine(machine, "Work", "BrowserCadArchives"),
                ConversionWorkRoot = Path.Combine(machine, "Work", "Conversion"),
                ClientLogRoot = Path.Combine(machine, "Logs", "Clients"),
                UsesFixedRuntimeDirectories = true,
                BackupRoot = string.IsNullOrWhiteSpace(backupRoot) ? "" : StorageLocationPolicy.Normalize(backupRoot)
            });
        if (defaults.Settings.BackupRoot.Length > 0)
            StorageBackupPlanner.ValidateDestination(defaults.Settings.BackupRoot,
                [new(business, ["业务存储"], true, true), new(machine, ["服务器工作与日志"], true, true)]);
        return defaults;
    }

    private static bool ContainsPublicWebDirectory(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("wwwroot", StringComparer.OrdinalIgnoreCase);

    private static bool Overlaps(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase)
        || first.StartsWith(second + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || second.StartsWith(first + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
