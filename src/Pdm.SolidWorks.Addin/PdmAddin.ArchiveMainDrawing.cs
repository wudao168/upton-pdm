using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private ArchiveMainDrawingReview ReadArchiveMainDrawing(CadTreeNode root, DocumentDto registered,
        ProjectDto project = null, bool identityOnly = false)
    {
        if (registered != null && (registered.Id != root.DocumentId || project != null && registered.ProjectId != project.Id))
            registered = null;
        var review = ArchiveMainDrawingReview.ForSource(root.FullPath, root.Configuration, registered?.Id, registered?.Name);
        review.IdentityOnly = identityOnly;
        review.HasComparisonFields = !identityOnly;
        if (project != null) review = review.ForProject(project.Id, project.Name, project.SerialNumbers);
        IModelDoc2 document;
        try
        {
            document = FindLoadedDocument(root.FullPath);
            if (document == null || !PathsEqual(document.GetPathName(), root.FullPath)) return review;
            if (root.Kind != CadDocumentKind.Drawing)
                review.Configuration = document.ConfigurationManager?.ActiveConfiguration?.Name ?? review.Configuration;
            review.DocumentLoaded = true;
        }
        catch (Exception error) when (IsPropertyReadError(error))
        {
            LogDiagnostic("存档主图身份读取", error);
            return review;
        }
        if (identityOnly) return review;

        // Only the optional display values are read here. A failed card lookup or
        // native property read cannot invalidate the verified document identity.
        try
        {
            var extension = document.Extension;
            if (extension == null) return review;
            var configuration = root.Kind == CadDocumentKind.Drawing ? null : review.Configuration;
            var session = ArchiveSession.Current;
            var cards = session?.MainDrawingPropertyCards;
            if (cards == null || project == null)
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
                catch (Exception error) when (IsMainDrawingAdvisoryReadError(error))
                {
                    LogDiagnostic("存档主图属性读取 · " + label, error);
                    return null;
                }
            }
        }
        catch (Exception error) when (IsMainDrawingAdvisoryReadError(error))
        {
            LogDiagnostic("存档主图属性读取", error);
        }
        return review;
    }

    private static bool IsMainDrawingAdvisoryReadError(Exception error) =>
        IsPropertyReadError(error) || error is System.Xml.XmlException or FormatException or InvalidCastException
            or System.Runtime.InteropServices.InvalidComObjectException or NotSupportedException or System.Security.SecurityException;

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

    private void VerifyArchiveMainDrawing(ArchiveMainDrawingReview confirmed, Guid projectId, DocumentDto registered,
        ProjectDto project = null)
    {
        project ??= availableProjects.FirstOrDefault(item => item.Id == projectId);
        if (confirmed == null) throw MainDrawingChanged("主图确认记录缺失");
        if (currentTree == null || !PathsEqual(currentTree.FullPath, confirmed.Path)) throw MainDrawingChanged("主图路径");
        if (project == null || project.Id != projectId || project.Id != confirmed.ProjectId)
            throw MainDrawingChanged("归属项目");
        // A new local file can receive its first binding during registration preflight.
        // Keep its original file-based name until the next selection.
        var actual = ReadArchiveMainDrawing(currentTree, confirmed.RegisteredDocumentId.HasValue ? registered : null,
            project, confirmed.IdentityOnly);
        var differences = string.Join("、", confirmed.Differences(actual));
        if (differences.Length != 0) throw MainDrawingChanged(differences);
        ArchiveSession.Current?.RecordMainDrawingChanges(confirmed.AdvisoryDifferences(actual));
    }

    private static InvalidOperationException MainDrawingChanged(string fields)
    {
        var message = "主图复核未通过（" + fields + "）。已取消原确认，请重新打开存档页核对并确认。";
        PluginDiagnosticLog.Record("存档主图复核", message);
        ArchiveSession.Current?.InvalidateMainDrawingConfirmation(message);
        return new InvalidOperationException(message);
    }

    private async Task<(ProjectDto Project, DocumentDto Document)> ReadLatestArchiveMainDrawingAsync(
        ArchiveMainDrawingReview confirmed, Guid projectId, CancellationToken token)
    {
        // One batch-level read of the current project and, when registered, only its root.
        // The caller reads native properties on the SOLIDWORKS STA after all awaited checks.
        var client = apiClient;
        var scope = client.EditJournalScope;
        var actor = authenticatedUsername;
        var projects = client.GetProjectsAsync(token);
        var document = confirmed.RegisteredDocumentId is Guid id
            ? client.GetDocumentAsync(id, token) : Task.FromResult<DocumentDto>(null);
        await Task.WhenAll(projects, document);
        token.ThrowIfCancellationRequested();
        if (client != apiClient || scope != client.EditJournalScope || actor != authenticatedUsername)
            throw MainDrawingChanged("登录范围");
        var project = (await projects).FirstOrDefault(item => item.Id == projectId);
        if (project == null || !project.CanSubmitArchive) throw MainDrawingChanged("归属项目或存档权限");
        return (project, await document);
    }
}
