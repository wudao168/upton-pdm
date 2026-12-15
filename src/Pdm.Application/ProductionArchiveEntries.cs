namespace Upton.Pdm.Application;

/// <summary>按发布包和源文件版本去重，保留清理文件名后重名的不同图档。</summary>
public sealed class ProductionArchiveEntries
{
    private readonly Dictionary<(Guid Package, Guid Document), Guid> versions = [];
    private readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);

    public string? Add(Guid packageId, Guid documentId, Guid versionId, string stem, string extension)
    {
        if (versions.TryGetValue((packageId, documentId), out var previous))
        {
            if (previous != versionId) throw new PdmConflictException("同一发布包中的图档版本不一致，请刷新后重试。");
            return null;
        }
        versions.Add((packageId, documentId), versionId);
        var path = stem + extension;
        for (var i = 2; !paths.Add(path); ++i) path = $"{stem} ({i}){extension}";
        return path;
    }
}
