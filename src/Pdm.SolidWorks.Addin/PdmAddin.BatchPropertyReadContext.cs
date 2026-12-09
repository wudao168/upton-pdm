using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private int batchPropertyStructureRevision;

    private sealed class BatchPropertyReadContext : IDisposable
    {
        private readonly PdmAddin owner;
        private readonly string operation;
        private readonly ArchiveReadContext loadedDocuments;
        private readonly Dictionary<string, (long Length, DateTime Modified, DateTime Created, NativePropertyCardTemplate Template)> templates =
            new Dictionary<string, (long, DateTime, DateTime, NativePropertyCardTemplate)>(StringComparer.OrdinalIgnoreCase);
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private IModelDoc2 componentRoot;
        private string componentConfiguration;
        private int structureRevision = -1;
        private ILookup<string, IComponent2> componentsByName;
        private ILookup<string, IComponent2> componentsByPath;
        private string[] unresolvedComponentPaths;
        private int scannedAssemblies;
        private int parsedTemplates;
        internal int LoadedCount, OpenCount;
        internal long LookupTicks, OpenTicks, CardTicks, PropertyTicks, CloseTicks;

        internal BatchPropertyReadContext(PdmAddin owner, string operation)
        {
            this.owner = owner;
            this.operation = operation;
            loadedDocuments = new ArchiveReadContext(owner);
        }

        internal IModelDoc2 FindLoaded(CadTreeNode node) =>
            owner.FindLoadedBatchDocumentCore(node, loadedDocuments.FindLoaded, FindComponent);

        internal Array CaptureOpenDocuments() => loadedDocuments.CaptureOpenDocuments();

        private IComponent2 FindComponent(IModelDoc2 root, CadTreeNode node)
        {
            var configuration = root.ConfigurationManager?.ActiveConfiguration?.Name;
            // Temporary file opens advance nativeLoadEpoch but leave the root
            // assembly's occurrences intact. Structure events have their own revision.
            if (!ReferenceEquals(root, componentRoot) || structureRevision != owner.batchPropertyStructureRevision
                || !string.Equals(configuration, componentConfiguration, StringComparison.OrdinalIgnoreCase))
            {
                var components = ReadBatchAssemblyComponents(root).Select(component =>
                {
                    var path = ReadBatchComponentPath(component, out var pathFailed);
                    return (Component: component, Name: ReadBatchComponentName(component),
                        Path: BatchComponentPathKey(path), PathFailed: pathFailed);
                }).ToArray();
                var byName = components.Where(component => !string.IsNullOrWhiteSpace(component.Name))
                    .ToLookup(component => component.Name, component => component.Component, StringComparer.OrdinalIgnoreCase);
                var byPath = components.Where(component => component.Path != null)
                    .ToLookup(component => component.Path, component => component.Component, StringComparer.OrdinalIgnoreCase);
                unresolvedComponentPaths = components.Where(component => component.PathFailed)
                    .Select(component => component.Name).ToArray();
                componentsByName = byName;
                componentsByPath = byPath;
                componentRoot = root;
                componentConfiguration = configuration;
                structureRevision = owner.batchPropertyStructureRevision;
                scannedAssemblies++;
            }

            var pathCandidates = componentsByPath[BatchComponentPathKey(node.FullPath)];
            var componentMatch = MatchBatchComponent(node,
                name => componentsByName[name].Where(component => string.Equals(ReadBatchComponentName(component), name, StringComparison.OrdinalIgnoreCase)),
                _ => pathCandidates);
            if (componentMatch != null) return componentMatch;

            if (pathCandidates.Any(component => { ReadBatchComponentPath(component, out var failed); return failed; })
                || unresolvedComponentPaths.Any(name => string.IsNullOrWhiteSpace(name)
                    || string.IsNullOrWhiteSpace(node.ComponentSelectionName)
                    || string.Equals(name, node.ComponentSelectionName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("装配组件路径暂不可核对，已保留内存图档并跳过属性读取。");
            return null;
        }

        internal NativePropertyCardTemplate LoadTemplate(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists) return NativePropertyCardTemplate.Missing();
            var key = file.FullName;
            var stamp = (file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
            if (templates.TryGetValue(key, out var cached)
                && stamp == (cached.Length, cached.Modified, cached.Created)) return cached.Template;

            var template = NativePropertyCardTemplate.Load(key);
            parsedTemplates++;
            file.Refresh();
            if (template.IsAvailable && file.Exists && stamp == (file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc))
                templates[key] = (stamp.Length, stamp.LastWriteTimeUtc, stamp.CreationTimeUtc, template);
            else
                templates.Remove(key);
            return template;
        }

        public void Dispose()
        {
            long Milliseconds(long ticks) => (long)(ticks * 1000.0 / Stopwatch.Frequency);
            LogOperation(operation + "分段耗时；内存复用=" + LoadedCount + "；临时打开=" + OpenCount
                + "；装配扫描=" + scannedAssemblies + "；属性卡解析=" + parsedTemplates
                + "；查找=" + Milliseconds(LookupTicks) + "毫秒；打开=" + Milliseconds(OpenTicks)
                + "毫秒；属性卡=" + Milliseconds(CardTicks) + "毫秒；属性值=" + Milliseconds(PropertyTicks)
                + "毫秒；关闭=" + Milliseconds(CloseTicks) + "毫秒；批次=" + elapsed.ElapsedMilliseconds + "毫秒");
        }
    }

    private static IComponent2[] ReadBatchAssemblyComponents(IModelDoc2 root) =>
        ((root as IAssemblyDoc)?.GetComponents(false) as Array)?.OfType<IComponent2>().ToArray() ?? Array.Empty<IComponent2>();

    private static string ReadBatchComponentPath(IComponent2 component) => ReadBatchComponentPath(component, out _);

    private static string ReadBatchComponentPath(IComponent2 component, out bool failed)
    {
        failed = false;
        try { return component.GetPathName(); }
        catch (Exception) { failed = true; return null; }
    }

    private static string ReadBatchComponentName(IComponent2 component)
    {
        try { return component.Name2; }
        catch (Exception error) when (error is COMException || error is InvalidComObjectException)
        { return null; }
    }

    private static string BatchComponentPathKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException || error is NotSupportedException || error is PathTooLongException)
        { return path; }
    }

    private static IComponent2 MatchBatchComponent(CadTreeNode node,
        Func<string, IEnumerable<IComponent2>> nameCandidates, Func<string, IEnumerable<IComponent2>> pathCandidates)
    {
        var nameMatches = string.IsNullOrWhiteSpace(node.ComponentSelectionName)
            ? Array.Empty<IComponent2>() : nameCandidates(node.ComponentSelectionName).ToArray();
        var hasPath = !string.IsNullOrWhiteSpace(node.FullPath);
        bool MatchesPath(IComponent2 component) => PathsEqual(ReadBatchComponentPath(component), node.FullPath);
        var component = hasPath ? nameMatches.FirstOrDefault(MatchesPath) : null;
        if (component != null || nameMatches.Length == 1)
            return component ?? nameMatches[0];
        if (!hasPath) return null;
        var pathMatches = pathCandidates(node.FullPath).Where(MatchesPath).Take(2).ToArray();
        return pathMatches.Length == 1 ? pathMatches[0] : null;
    }
}
