using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks;

internal sealed class ControlledOpenBoundary : IDisposable
{
    [ThreadStatic] private static ControlledOpenBoundary current;
    private readonly ControlledOpenBoundary previous;
    private readonly Dictionary<string, string> paths;
    private readonly Dictionary<string, RetainedLocalReference> localReferences;
    private readonly string rootFileName;
    private readonly string controlledDirectory;
    private readonly HashSet<string> archivedToolboxPaths;
    private readonly HashSet<string> blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private string inspectionFile;
    internal static bool IsActive => current != null;

    internal ControlledOpenBoundary(string directory, ControlledOpenManifestDto manifest)
    {
        paths = Paths(directory, manifest);
        controlledDirectory = Path.GetFullPath(directory);
        localReferences = manifest.RetainedLocalReferences;
        rootFileName = Path.GetFileName(manifest.RootRelativePath);
        archivedToolboxPaths = new HashSet<string>((manifest.ReferenceIssues ?? new List<OpenReferenceIssueDto>())
            .Where(issue => issue?.IsToolbox == true && issue.OwnerDocumentId.HasValue && !string.IsNullOrWhiteSpace(issue.OriginalPath))
            .Select(issue => issue.OriginalPath), StringComparer.OrdinalIgnoreCase);
        previous = current;
        current = this;
    }

    internal static Dictionary<string, string> Paths(string directory, ControlledOpenManifestDto manifest)
    {
        var paths = manifest.Files.ToDictionary(file => file.FileName,
            file => ControlledReferenceMaterializer.ManifestPath(directory, file), StringComparer.OrdinalIgnoreCase);
        foreach (var record in manifest.RetainedLocalReferences.Values)
        {
            if (paths.ContainsKey(record.FileName) || record.Paths.Any(path => !record.Matches(path)))
                throw new InvalidOperationException("本地新增引用与恢复时的校验记录不一致，文件和草稿已保留：" + record.FileName);
            paths.Add(record.FileName, record.SourcePath);
        }
        return paths;
    }

    internal static HashSet<string> RequireLoadedSources(ISldWorks application, string rootPath, ControlledOpenManifestDto manifest)
    {
        var expected = Paths(Path.GetDirectoryName(rootPath), manifest);
        return VerifyLoadedSourcePaths(application, rootPath, expected, manifest.RetainedLocalReferences);
    }

    internal void RequireArchiveSources(ISldWorks application, string rootPath)
        => VerifyLoadedSourcePaths(application, rootPath, paths, localReferences);

    private static HashSet<string> VerifyLoadedSourcePaths(ISldWorks application, string rootPath,
        Dictionary<string, string> expected, Dictionary<string, RetainedLocalReference> retained)
    {
        var loadedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var browser = new Lazy<string>(() => SolidWorksToolboxPaths.BrowserDirectory(application));
        foreach (var model in (application.GetDocuments() as Array)?.OfType<IModelDoc2>() ?? Enumerable.Empty<IModelDoc2>())
        {
            var actual = model.GetPathName();
            if (!string.IsNullOrWhiteSpace(actual)) loadedPaths.Add(actual);
            if (!string.IsNullOrWhiteSpace(actual) && retained.TryGetValue(Path.GetFileName(actual), out var local)
                && local.Matches(actual))
            {
                if (local.Managed && !local.Editable && model.GetSaveFlag())
                    throw new InvalidOperationException("新装入的PLM零件仍有未保存修改，原窗口和文件已保留，请先核对该零件的编辑权限：" + local.FileName);
                continue;
            }
            if (!string.IsNullOrWhiteSpace(actual) && expected.TryGetValue(Path.GetFileName(actual), out var target)
                && !string.Equals(Path.GetFullPath(actual), target, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(Path.GetFileName(actual), Path.GetFileName(rootPath), StringComparison.OrdinalIgnoreCase)
                    && SolidWorksToolboxPaths.IsBrowserPart(actual, browser.Value)) continue;
                throw new InvalidOperationException("已打开另一目录的同名图档，未加载PLM副本，原窗口及修改均保留。请先保存并关闭该同名图档后重试。"
                    + "\r\n当前来源：" + actual + "\r\nPLM工作副本：" + target);
            }
        }
        return loadedPaths;
    }

    internal static bool Reject(string path)
    {
        if (current == null || string.IsNullOrWhiteSpace(path)) return false;
        var full = Path.GetFullPath(path);
        if (string.Equals(full, current.inspectionFile, StringComparison.OrdinalIgnoreCase)) return false;
        if (current.localReferences.TryGetValue(Path.GetFileName(full), out var local) && local.Allows(full)) return false;
        if (current.paths.TryGetValue(Path.GetFileName(full), out var expected))
        {
            if (string.Equals(full, expected, StringComparison.OrdinalIgnoreCase)) return false;
        }
        else
        {
            // Inspection can resolve newly added native files already in this working
            // directory. A known archived name still requires its exact controlled path.
            if (current.inspectionFile != null && ManagedCadPaths.IsWithin(full, current.controlledDirectory)
                && PdmAddin.IsNativeModelReference(full)) return false;
            // Generated embedded documents are verified against their native owner
            // after loading; they are never substituted by an ordinary disk file.
            if (PdmAddin.IsSolidWorksTemporaryVirtualComponentPath(full) || NativeArchiveManifest.IsInterconnectCachePath(full)) return false;
        }
        current.blocked.Add(full);
        PluginDiagnosticLog.Record("受控打开拦截", "已阻止加载受控清单之外的文件：" + full);
        return true;
    }

    internal void SetInspectionFile(string path)
    {
        if (path == null) { inspectionFile = null; return; }
        var full = Path.GetFullPath(path);
        if (inspectionFile != null || paths.ContainsKey(Path.GetFileName(full)))
            throw new InvalidOperationException("临时读取副本与已受控图档发生路径冲突。");
        inspectionFile = full;
    }

    internal void Verify(ISet<string> missingComponents = null, ISldWorks application = null)
    {
        var unexpected = blocked.Where(path => missingComponents?.Contains(path) != true).ToList();
        bool IsOptionalPart(string path) => string.Equals(Path.GetExtension(path), ".SLDPRT", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Path.GetFileName(path), rootFileName, StringComparison.OrdinalIgnoreCase);
        // Confirmed Toolbox requests can be omitted from the returned tree even
        // when the callback cancels their load. A managed file keeps its strict path rule.
        if (unexpected.Any(IsOptionalPart))
        {
            var browser = SolidWorksToolboxPaths.BrowserDirectory(application);
            unexpected.RemoveAll(path =>
            {
                if (!IsOptionalPart(path) || paths.ContainsKey(Path.GetFileName(path))
                    || !archivedToolboxPaths.Contains(path) && !SolidWorksToolboxPaths.IsBrowserPart(path, browser)) return false;
                PluginDiagnosticLog.Record("Toolbox引用提醒", "受控打开未加载包外标准件：" + path);
                return true;
            });
        }
        unexpected.RemoveAll(path =>
        {
            if (paths.ContainsKey(Path.GetFileName(path))) return false;
            missingComponents?.Add(path);
            PluginDiagnosticLog.Record("受控引用提醒", "已跳过未入包的文件：" + path);
            return true; // Reject already denied this load. No external bytes were accepted.
        });
        if (unexpected.Count > 0)
            throw new InvalidOperationException("已阻止图档加载原目录或其他非受控文件，尚未完成打开；请核对PLM引用定位。原文件和已有窗口均保留：\r\n"
                + string.Join("\r\n", unexpected.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)));
    }

    public void Dispose() { current = previous; }
}
