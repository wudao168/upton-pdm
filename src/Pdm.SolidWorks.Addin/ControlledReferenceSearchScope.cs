using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks;

internal sealed class ControlledReferenceSearchScope : IDisposable
{
    [ThreadStatic] private static ControlledReferenceSearchScope current;
    private readonly ISldWorks application;
    private readonly ControlledOpenManifestDto manifest;
    private readonly ControlledReferenceSearchScope previous;
    private readonly DSldWorksEvents_Event nativeEvents;
    private readonly Dictionary<string, string> omittedStepTargets;
    private readonly string previousDirectory;
    private readonly string rootPath;
    private readonly string previousFolders;
    private readonly bool previousSearchRules;
    private readonly bool restoreToolboxSearch;
    private readonly ControlledOpenBoundary boundary;
    private Exception redirectFailure;

    public ControlledReferenceSearchScope(ISldWorks application, string rootPath, ControlledOpenManifestDto manifest)
    {
        this.application = application;
        this.manifest = manifest;
        this.rootPath = rootPath;
        previousDirectory = application.GetCurrentWorkingDirectory() ?? string.Empty;
        previousFolders = application.GetSearchFolders((int)swSearchFolderTypes_e.swDocumentType) ?? string.Empty;
        previousSearchRules = application.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swUseFolderSearchRules);
        var directory = Path.GetDirectoryName(rootPath);
        var owners = new HashSet<Guid>(manifest.Files.Select(file => file.DocumentId));
        var omittedSteps = (manifest.ReferenceIssues ?? new List<OpenReferenceIssueDto>())
            .Where(issue => issue?.OwnerDocumentId is Guid id && owners.Contains(id))
            .Select(issue => ArchiveMissingReferencePolicy.OmittedAuxiliarySource(issue.Reason))
            .Where(source => source != null && IsStep(source)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        omittedStepTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (omittedSteps.Length > 0)
        {
            var authorized = new HashSet<string>(manifest.Files.Select(file => ControlledReferenceMaterializer.ManifestPath(directory, file))
                .Concat(manifest.RetainedLocalReferences.Values.SelectMany(record => record.Paths)), StringComparer.OrdinalIgnoreCase);
            foreach (var source in omittedSteps.Where(source => !authorized.Contains(source)))
                omittedStepTargets.Add(source, Path.Combine(directory,
                    ".uplm-omitted-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source)));
        }
        boundary = new ControlledOpenBoundary(directory, manifest);
        if (omittedStepTargets.Count != 0)
        {
            try
            {
                nativeEvents = application as DSldWorksEvents_Event
                    ?? throw new InvalidOperationException("SolidWorks未提供引用通知接口。");
                nativeEvents.ReferencedFilePreNotify2 += RedirectOmittedStep;
            }
            catch (Exception error)
            {
                boundary.Dispose();
                throw new IOException("SolidWorks引用通知暂不可用，尚未打开含包外STEP引用的工作副本。", error);
            }
        }
        previous = current;
        current = this;
        var folders = manifest.Files.Select(file => Path.GetDirectoryName(ControlledReferenceMaterializer.ManifestPath(directory, file)))
            .Concat(manifest.RetainedLocalReferences.Values.SelectMany(record => record.Paths).Select(Path.GetDirectoryName))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        try
        {
            var option = (int)swUserPreferenceToggle_e.swUseFolderAsDefaultSearchLocation;
            restoreToolboxSearch = application.GetUserPreferenceToggle(option);
            if (restoreToolboxSearch)
            {
                application.SetUserPreferenceToggle(option, false);
                if (application.GetUserPreferenceToggle(option))
                    PluginDiagnosticLog.Record("受控搜索目录", "未能暂停本机Toolbox自动搜索，将核对实际加载来源。");
            }
        }
        catch (Exception error)
        {
            PluginDiagnosticLog.Record("受控搜索目录", "暂停本机Toolbox自动搜索失败，将核对实际加载来源：" + error);
        }
        try
        {
            application.SetCurrentWorkingDirectory(directory);
            if (!application.SetSearchFolders((int)swSearchFolderTypes_e.swDocumentType, string.Join(";", folders)))
                PluginDiagnosticLog.Record("受控搜索目录", "搜索目录设置未完成，将核对实际加载来源。");
            application.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swUseFolderSearchRules, true);
            if (!application.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swUseFolderSearchRules))
                PluginDiagnosticLog.Record("受控搜索目录", "搜索规则未启用，将核对实际加载来源。");
        }
        catch (Exception error)
        {
            PluginDiagnosticLog.Record("受控搜索目录", "搜索目录设置失败，将尝试原生打开并核对实际来源：" + error);
        }
    }

    private static bool IsStep(string source) => string.Equals(Path.GetExtension(source), ".step", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.GetExtension(source), ".stp", StringComparison.OrdinalIgnoreCase);

    internal static bool CanRedirectOmittedStep(ISldWorks app, ControlledOpenManifestDto manifest, string source)
        => current != null && ReferenceEquals(current.application, app) && ReferenceEquals(current.manifest, manifest)
            && current.omittedStepTargets.ContainsKey(source);

    private int RedirectOmittedStep(string source, int status)
    {
        if (current != this || string.IsNullOrWhiteSpace(source) || !omittedStepTargets.TryGetValue(source, out var missing)) return 0;
        try
        {
            if (File.Exists(missing) || Directory.Exists(missing)) throw new IOException("辅助引用的隔离位置已被占用。");
            application.SetPromptFilename2(missing, string.Empty);
            PluginDiagnosticLog.Record("受控引用提醒", "已跳过本次未纳入存档的STEP来源：" + source);
            return 1;
        }
        catch (Exception error)
        {
            redirectFailure = error;
            return 1;
        }
    }

    internal void VerifyLoadedSources(ISet<string> missingComponents = null)
    {
        if (redirectFailure != null) throw new IOException("SolidWorks未能确认包外STEP引用已隔离，原图档已保留。", redirectFailure);
        boundary.Verify(missingComponents, application);
    }

    internal void SetInspectionFile(string path) => boundary.SetInspectionFile(path);

    internal void VerifyArchiveSources() => boundary.RequireArchiveSources(application, rootPath);

    public void Dispose()
    {
        current = previous;
        if (nativeEvents != null)
        {
            try { nativeEvents.ReferencedFilePreNotify2 -= RedirectOmittedStep; }
            catch (Exception error) { PluginDiagnosticLog.Record("受控搜索目录", "恢复原生引用事件失败：" + error); }
        }
        boundary.Dispose();
        if (restoreToolboxSearch)
        {
            try { application.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swUseFolderAsDefaultSearchLocation, true); }
            catch (Exception error) { PluginDiagnosticLog.Record("受控搜索目录", "恢复本机Toolbox自动搜索失败：" + error); }
        }
        try { application.SetSearchFolders((int)swSearchFolderTypes_e.swDocumentType, previousFolders); }
        catch (Exception error) { PluginDiagnosticLog.Record("受控搜索目录", "恢复原搜索目录失败：" + error); }
        try { application.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swUseFolderSearchRules, previousSearchRules); }
        catch (Exception error) { PluginDiagnosticLog.Record("受控搜索目录", "恢复原搜索规则失败：" + error); }
        try { application.SetCurrentWorkingDirectory(previousDirectory); }
        catch (Exception error) { PluginDiagnosticLog.Record("受控搜索目录", "恢复原工作目录失败：" + error); }
    }
}
