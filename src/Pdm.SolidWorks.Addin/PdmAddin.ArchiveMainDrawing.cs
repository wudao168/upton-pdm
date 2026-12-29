using System;
using System.Collections.Generic;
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
            Configuration = root.Configuration?.Trim(),
            HasComparisonFields = true
        };
        if (projectId is Guid id)
        {
            var project = availableProjects.FirstOrDefault(item => item.Id == id);
            if (project != null) review = review.ForProject(id, project.Name, project.SerialNumbers);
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
            var session = ArchiveSession.Current;
            var cards = session?.MainDrawingPropertyCards;
            if (cards == null || !projectId.HasValue)
            {
                cards = DiscoverNativePropertyCards();
                if (session != null) session.MainDrawingPropertyCards = cards;
            }
            var card = ResolveActiveNativePropertyCard(root, cards, document);
            if (card == null && cards.TryGetValue(root.Kind, out var candidates) && candidates.Count > 1) return review;
            var fields = card?.Fields ?? Array.Empty<NativePropertyCardField>();
            var fileManager = extension.CustomPropertyManager[""];
            var configurationManager = string.IsNullOrWhiteSpace(configuration)
                ? null : extension.CustomPropertyManager[configuration];
            review.MaterialName = ReadField("物料名称", "NT", "物料名称");
            review.DrawingNumber = ReadField("图号", "图号");
            review.Model = ReadField("型号", "型号");

            string ReadField(string label, params string[] historicalKeys)
            {
                try
                {
                    return ReadArchiveMainField(fields, label, historicalKeys, configurationManager, fileManager,
                        !string.IsNullOrWhiteSpace(configuration), root.Kind == CadDocumentKind.Drawing);
                }
                catch (Exception error) when (IsPropertyReadError(error))
                {
                    LogDiagnostic("存档主图属性读取 · " + label, error);
                    return null;
                }
            }
        }
        catch (Exception error) when (IsPropertyReadError(error) || error is System.Xml.XmlException)
        {
            LogDiagnostic("存档主图属性读取", error);
        }
        return review;
    }

    private static string ReadArchiveMainField(IReadOnlyList<NativePropertyCardField> fields, string label,
        string[] historicalKeys, ICustomPropertyManager configuration, ICustomPropertyManager file,
        bool hasConfiguration, bool isDrawing)
    {
        var mapped = fields.Where(field => string.Equals(field.EditorPropertyName, label, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var scopedKeys = mapped.Where(field => field.ConfigurationSpecific && !isDrawing).Select(field => field.PropertyName)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var fileKeys = mapped.Where(field => !field.ConfigurationSpecific || isDrawing).Select(field => field.PropertyName)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (scopedKeys.Length > 1 || fileKeys.Length > 1) return null;
        if (mapped.Length == 0)
        {
            scopedKeys = historicalKeys;
            fileKeys = historicalKeys;
        }
        if (scopedKeys.Length != 0 && (hasConfiguration || mapped.Length != 0)
            && TryReadMainFieldKeys(configuration, scopedKeys, out var configured)) return configured;
        return fileKeys.Length != 0 && TryReadMainFieldKeys(file, fileKeys, out var common) ? common : string.Empty;
    }

    private static bool TryReadMainFieldKeys(ICustomPropertyManager manager, string[] keys, out string value)
    {
        value = null;
        if (manager == null) return true;
        foreach (var key in keys)
        {
            // Read without changing the active configuration or rebuilding the source document.
            var result = manager.Get6(key, true, out var raw, out var resolved, out var evaluated, out var linked);
            if (result == (int)swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent) continue;
            raw = raw?.Trim();
            if ((evaluated || result == (int)swCustomInfoGetResult_e.swCustomInfoGetResult_ResolvedValue)
                && !string.IsNullOrWhiteSpace(resolved))
                value = resolved.Trim();
            else if (!linked && !string.IsNullOrWhiteSpace(raw) && !raw.StartsWith("$", StringComparison.Ordinal)
                && !raw.StartsWith("=", StringComparison.Ordinal))
                value = raw;
            else if (!linked && string.IsNullOrWhiteSpace(raw))
                value = string.Empty;
            // An empty declared value or an unreadable expression must not be replaced by an old alias.
            return true;
        }
        return false;
    }

    private void VerifyArchiveMainDrawing(ArchiveMainDrawingReview confirmed, Guid projectId)
    {
        if (confirmed == null || currentTree == null || !PathsEqual(currentTree.FullPath, confirmed.Path)
            || !confirmed.SameAs(ReadArchiveMainDrawing(currentTree, projectId)))
            throw new InvalidOperationException("项目序列号、主图或主图属性已变化，请重新打开存档页核对并确认。");
    }
}
