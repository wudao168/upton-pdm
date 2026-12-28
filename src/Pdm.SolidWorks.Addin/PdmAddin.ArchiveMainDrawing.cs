using System;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private ArchiveMainDrawingReview ReadArchiveMainDrawing(CadTreeNode root, Guid? projectId = null)
    {
        var review = new ArchiveMainDrawingReview
        {
            Path = root.FullPath,
            Name = root.DisplayName?.Trim(),
            Configuration = root.Configuration?.Trim()
        };
        if (projectId is Guid id)
        {
            review.ProjectId = id;
            review.Serial = ArchiveMainDrawingReview.ProjectSerial(availableProjects.FirstOrDefault(project => project.Id == id)?.SerialNumbers);
        }
        try
        {
            var document = FindLoadedDocument(root.FullPath);
            if (document == null || !PathsEqual(document.GetPathName(), root.FullPath)) return review;
            review.DocumentLoaded = true;
            if (root.Kind != CadDocumentKind.Drawing)
                review.Configuration = document.ConfigurationManager?.ActiveConfiguration?.Name ?? review.Configuration;
            var extension = document.Extension;
            if (extension == null) return review;
            var configuration = root.Kind == CadDocumentKind.Drawing ? null : review.Configuration;
            if (!string.IsNullOrWhiteSpace(configuration))
            {
                var manager = extension.CustomPropertyManager[configuration];
                if (manager == null) return review;
                if (TryReadArchiveMainModel(manager, out var configured))
                {
                    review.Model = configured;
                    return review;
                }
            }
            if (TryReadArchiveMainModel(extension.CustomPropertyManager[""], out var common))
                review.Model = common;
        }
        catch (Exception error) when (IsPropertyReadError(error))
        {
            LogDiagnostic("存档主图型号读取", error);
        }
        return review;
    }

    private static bool TryReadArchiveMainModel(ICustomPropertyManager manager, out string model)
    {
        model = null;
        if (manager == null) return false;
        // Cached lookup avoids rebuilds and configuration changes on the user's open document.
        var result = manager.Get6("型号", true, out var raw, out var resolved, out var evaluated, out var linked);
        if (result == (int)swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent) return false;
        raw = raw?.Trim();
        if ((evaluated || result == (int)swCustomInfoGetResult_e.swCustomInfoGetResult_ResolvedValue)
            && !string.IsNullOrWhiteSpace(resolved))
            model = resolved.Trim();
        else if (!linked && !string.IsNullOrWhiteSpace(raw) && !raw.StartsWith("$", StringComparison.Ordinal)
            && !raw.StartsWith("=", StringComparison.Ordinal))
            model = raw;
        // An unresolved configured expression must not silently pass using a file-level value.
        return model != null || linked || !string.IsNullOrWhiteSpace(raw);
    }

    private void VerifyArchiveMainDrawing(ArchiveMainDrawingReview confirmed, Guid projectId)
    {
        if (confirmed == null || currentTree == null || !PathsEqual(currentTree.FullPath, confirmed.Path)
            || !confirmed.SameAs(ReadArchiveMainDrawing(currentTree, projectId)))
            throw new InvalidOperationException("项目序列号、主图或主图属性已变化，请重新打开存档页核对并确认。");
    }
}
