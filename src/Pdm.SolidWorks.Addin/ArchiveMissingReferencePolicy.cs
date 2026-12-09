using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Upton.Pdm.Domain;

namespace Upton.Pdm.SolidWorks;

// A reference warning never supplies bytes, a document identity or a version.
internal static class ArchiveMissingReferencePolicy
{
    internal const string WarningPrefix = "存档引用提示：";
    private const string ToolboxWarningPrefix = ArchiveWarningPolicy.ToolboxReferenceWarningPrefix;
    private const string MissingReason = "引用文件缺失，未勾选，本次不上传";
    private const string ToolboxReason = ArchiveWarningPolicy.ToolboxReferenceWarningReason;
    private const string OutsideAuxiliaryReason = "辅助引用位于已确认的源目录之外，未上传其内容";

    internal static string OmittedAuxiliarySource(string warning)
    {
        if (warning == null || !warning.StartsWith(WarningPrefix, StringComparison.Ordinal)) return null;
        var end = warning.IndexOf("；" + OutsideAuxiliaryReason + "；", WarningPrefix.Length, StringComparison.Ordinal);
        if (end <= WarningPrefix.Length) return null;
        var path = warning.Substring(WarningPrefix.Length, end - WarningPrefix.Length);
        return Path.IsPathRooted(path) ? path : null;
    }
    internal static IEnumerable<string> ArchivedMissingPaths(IEnumerable<string> warnings)
        => ReadArchivedMissingReferences(warnings).Select(reference => reference.Path);

    internal static IEnumerable<ToolboxReferenceEvidence> ArchivedToolboxReferences(IEnumerable<string> warnings)
        => ReadArchivedMissingReferences(warnings).Where(reference => reference.Toolbox)
            .Select(reference => new ToolboxReferenceEvidence(reference.Path, reference.Path, reference.Instance, true));

    private static IEnumerable<(string Path, bool Toolbox, string Instance)> ReadArchivedMissingReferences(IEnumerable<string> warnings)
    {
        foreach (var warning in warnings ?? Array.Empty<string>())
        {
            if (!IsRecordedReferenceWarning(warning)) continue;
            if (ArchiveWarningPolicy.TryReadToolboxReferenceWarning(warning, out var toolboxPath, out var instance))
            {
                yield return (toolboxPath, true, instance);
                continue;
            }
            var toolbox = warning.StartsWith(ToolboxWarningPrefix, StringComparison.Ordinal);
            var start = toolbox ? ToolboxWarningPrefix.Length : WarningPrefix.Length;
            var end = warning.IndexOf("；" + MissingReason + "；", start, StringComparison.Ordinal);
            var toolboxEnd = warning.IndexOf("；" + ToolboxReason + "；", start, StringComparison.Ordinal);
            if (end < 0) end = toolboxEnd;
            if (end <= start) continue;
            var path = warning.Substring(start, end - start);
            if (!Path.IsPathRooted(path)) continue;
            yield return (path, false, string.Empty);
        }
    }
    internal static bool IsRecordedReferenceWarning(string warning) => warning != null
        && (warning.StartsWith(WarningPrefix, StringComparison.Ordinal) || warning.StartsWith(ToolboxWarningPrefix, StringComparison.Ordinal));
    internal static bool BlockMissingReferences { get; set; }

    internal static IEnumerable<CadTreeNode> Walk(CadTreeNode root)
    {
        var visited = new HashSet<CadTreeNode>();
        var pending = new Stack<CadTreeNode>();
        if (root != null) pending.Push(root);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (!visited.Add(node)) continue;
            yield return node;
            foreach (var child in node.Children.Concat(node.ReferencedModels)) pending.Push(child);
        }
    }

    internal static void ReportEarly(CadTreeNode root)
    {
        var missing = Walk(root).Where(node => node.Status == CadReferenceStatus.Missing && !node.IsUnverifiedToolboxFallback)
            .GroupBy(node => node.FullPath ?? node.FileName, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
        if (missing.Length == 0) return;
        foreach (var node in missing)
            PluginDiagnosticLog.Record("存档缺件", node.FileName + "；" + node.FullPath);
    }

    internal static void Prepare(CadTreeNode context, IReadOnlyList<CadTreeNode> selected,
        IEnumerable<string> confirmedSelection = null)
    {
        var paths = new HashSet<string>(selected.Select(node => node.FullPath), StringComparer.OrdinalIgnoreCase);
        if (confirmedSelection != null) paths.UnionWith(confirmedSelection);
        foreach (var node in Walk(context)) node.ConfirmedArchivePaths = paths;
        var embedded = new HashSet<CadTreeNode>(NativeArchiveManifest.EmbeddedVirtualNodes(context, false));
        foreach (var owner in selected)
        {
            if (!File.Exists(owner.FullPath))
                throw new IOException("已勾选图档的本地文件不存在或不可访问，尚未上传：" + owner.FileName + "；路径：" + owner.FullPath);
            owner.IsOutsideNativeFileScope = false;
            foreach (var node in Walk(owner))
            {
                if (node == owner || paths.Contains(node.FullPath) || embedded.Contains(node) || node.Status == CadReferenceStatus.Virtual
                    || node.IsStoredImport || node.IsUnverifiedToolboxFallback) continue;
                if (!string.IsNullOrWhiteSpace(node.FullPath) && !File.Exists(node.FullPath))
                    TryOmitMissing(owner, node.FullPath, node);
                else if (!node.DocumentId.HasValue && !PdmAddin.IsSolidWorksTemporaryVirtualComponentPath(node.FullPath))
                    OmitUnselected(owner, node);
            }
        }
    }

    internal static bool TryOmitMissing(CadTreeNode owner, string path, CadTreeNode reference = null)
    {
        if (reference?.IsUnverifiedToolboxFallback == true || owner?.UnverifiedToolboxReferences.Contains(path) == true) return true;
        if (owner == null || ReferenceEquals(owner, reference)
            || string.Equals(owner.FullPath, path, StringComparison.OrdinalIgnoreCase)
            || owner.ConfirmedArchivePaths?.Contains(path) == true || File.Exists(path)) return false;
        Record(owner, path, MissingReason);
        foreach (var node in Walk(owner).Where(node => node != owner && string.Equals(node.FullPath, path, StringComparison.OrdinalIgnoreCase)))
            node.IsOutsideNativeFileScope = true;
        if (reference != null) reference.IsOutsideNativeFileScope = true;
        return true;
    }

    internal static void OmitUnselected(CadTreeNode owner, CadTreeNode reference)
    {
        if (reference.IsUnverifiedToolboxFallback || owner?.UnverifiedToolboxReferences.Contains(reference.FullPath) == true) return;
        if (owner?.ConfirmedArchivePaths == null || owner.ConfirmedArchivePaths.Contains(reference.FullPath)) return;
        if (reference.IsImportedSourceFile)
        {
            if (!CanIncludeAuxiliarySource(owner, reference.FullPath)) RecordUnselected(owner, reference);
            return;
        }
        ArchiveWarningGate.Check("OutsideVault", owner.FileName + " → " + reference.FileName + "：引用未纳入本次勾选；请调整提交范围或联系管理员。");
        RecordUnselected(owner, reference);
    }

    internal static bool CanIncludeAuxiliarySource(CadTreeNode owner, string source)
    {
        var confirmed = owner?.ConfirmedArchivePaths;
        if (confirmed == null || confirmed.Contains(source)) return true;
        if (!Path.IsPathRooted(source)) return false;

        // Only folders of confirmed native files can contribute implicit auxiliary
        // sources. A staged STEP must not create a new source root on a rescan.
        bool IsInSourceDirectory(string native) => confirmed.Contains(native)
            && new[] { ".SLDPRT", ".SLDASM", ".SLDDRW", ".SLDLFP" }.Contains(Path.GetExtension(native), StringComparer.OrdinalIgnoreCase)
            && ManagedCadPaths.IsWithin(source, Path.GetDirectoryName(native));

        return IsInSourceDirectory(owner.FullPath) || confirmed.Any(IsInSourceDirectory);
    }

    internal static void RecordUnselected(CadTreeNode owner, CadTreeNode reference)
    {
        reference.IsOutsideNativeFileScope = true;
        foreach (var node in Walk(owner).Where(node => node != owner && string.Equals(node.FullPath, reference.FullPath, StringComparison.OrdinalIgnoreCase)))
            node.IsOutsideNativeFileScope = true;
        var reason = reference.IsImportedSourceFile && !CanIncludeAuxiliarySource(owner, reference.FullPath)
            ? OutsideAuxiliaryReason : "引用未纳入本次勾选，未上传其内容或修改";
        Record(owner, reference.FullPath, reason,
            structureAffected: !reference.IsImportedSourceFile);
    }

    internal static void OmitUnverifiedCopiedReference(CadTreeNode owner, CadTreeNode reference)
    {
        reference.IsOutsideNativeFileScope = true;
        Record(owner, reference.FullPath, MissingReason + "；旧目录压缩零件与当前目录副本尚未确认一致，保留原引用证据");
    }

    internal static void WarnToolbox(CadTreeNode owner, CadTreeNode reference, IReadOnlyList<string> savedPaths)
    {
        MarkToolboxFallback(reference);
        foreach (var source in savedPaths.Count == 0 ? new[] { reference.FullPath } : savedPaths)
            ApplyToolboxEvidence(owner, new ToolboxReferenceEvidence(source, reference.FullPath, reference.InstancePath,
                reference.Status == CadReferenceStatus.Missing));
    }

    internal static void ApplyToolboxEvidence(CadTreeNode owner, ToolboxReferenceEvidence evidence)
    {
        if (!owner.ToolboxEvidence.Contains(evidence)) owner.ToolboxEvidence.Add(evidence);
        owner.UnverifiedToolboxReferences.Add(evidence.SourcePath);
        owner.UnverifiedToolboxReferences.Add(evidence.ActualPath);
        foreach (var reference in owner.Children.Where(child => child.Role == CadReferenceRole.Component
            && (string.Equals(child.FullPath, evidence.ActualPath, StringComparison.OrdinalIgnoreCase)
                || child.Status == CadReferenceStatus.Missing && string.Equals(child.FullPath, evidence.SourcePath, StringComparison.OrdinalIgnoreCase))))
            MarkToolboxFallback(reference);
        var loaded = evidence.Missing ? "未加载" : ArchiveReferencePath.Visible(evidence.ActualPath);
        // The general missing/outside-vault prefixes are interpreted by old and
        // new servers as configurable blocking warnings. Toolbox is advisory.
        owner.ReferenceWarnings.RemoveAll(message => message.StartsWith(WarningPrefix + evidence.SourcePath + "；", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith(WarningPrefix + evidence.ActualPath + "；", StringComparison.OrdinalIgnoreCase));
        Record(owner, evidence.SourcePath, ToolboxReason + "；实例 " + evidence.InstancePath + "；实际来源 " + loaded, ToolboxWarningPrefix);
    }

    private static void MarkToolboxFallback(CadTreeNode reference)
    {
        reference.IsUnverifiedToolboxFallback = true;
        reference.IsOutsideNativeFileScope = true;
    }

    internal sealed class ToolboxReferenceEvidence : IEquatable<ToolboxReferenceEvidence>
    {
        internal readonly string SourcePath, ActualPath, InstancePath;
        internal readonly bool Missing;

        internal ToolboxReferenceEvidence(string sourcePath, string actualPath, string instancePath, bool missing)
        {
            SourcePath = sourcePath; ActualPath = actualPath; InstancePath = instancePath; Missing = missing;
        }

        public bool Equals(ToolboxReferenceEvidence other) => other != null && Missing == other.Missing
            && StringComparer.OrdinalIgnoreCase.Equals(SourcePath, other.SourcePath)
            && StringComparer.OrdinalIgnoreCase.Equals(ActualPath, other.ActualPath)
            && StringComparer.OrdinalIgnoreCase.Equals(InstancePath, other.InstancePath);
        public override bool Equals(object value) => Equals(value as ToolboxReferenceEvidence);
        public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(SourcePath);
    }

    private static void Record(CadTreeNode owner, string path, string reason, string warningPrefix = WarningPrefix,
        bool structureAffected = true)
    {
        var prefix = warningPrefix + path + "；";
        owner.StructureIndexPending |= structureAffected;
        if (owner.ReferenceWarnings.Any(message => message.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return;
        var message = prefix + reason + (structureAffected ? "；原有关联保留，结构待补全" : "；原有关联保留");
        owner.ReferenceWarnings.Add(message);
        PluginDiagnosticLog.Record("引用提示", owner.FileName + "：" + message);

    }
}
