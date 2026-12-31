#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Upton.Pdm.SolidWorks;

// A physical file can occur many times. A decision is per file, never per tree row.
internal sealed class DocumentRenameReviewItem
{
    internal string SourcePath { get; set; }
    internal string TargetPath { get; set; }
    internal string PreferredParentPath { get; set; }
    internal string GlobalBlockReason { get; set; }
    internal string CopyBlockReason { get; set; }
    internal string[] ParentPaths { get; set; } = Array.Empty<string>();
    internal string[] DrawingPaths { get; set; } = Array.Empty<string>();
    internal string[] OtherReferencePaths { get; set; } = Array.Empty<string>();
    internal string RenameDrawingPath { get; set; }
    internal string RenameDrawingTargetPath { get; set; }
    internal string CopyParentPath { get; set; }
}

internal sealed class DocumentRenamePlan
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    internal readonly Dictionary<string, string> Moves = new(Paths);
    internal readonly Dictionary<string, string> Copies = new(Paths);
    // Keyed by ORIGINAL owner path, then by the exact path saved by the CAD application.
    internal readonly Dictionary<string, Dictionary<string, string>> Replacements = new(Paths);
    internal readonly HashSet<string> Writes = new(Paths);
    internal readonly HashSet<string> Observed = new(Paths);
    internal string FinalPath(string path) => Moves.TryGetValue(path, out var result) ? result : path;
    internal IEnumerable<string> Targets => Moves.Values.Concat(Copies.Values);

    internal static DocumentRenamePlan Create(IEnumerable<DocumentRenameReviewItem> decisions,
        IReadOnlyDictionary<string, Dictionary<string, string>> references)
    {
        var plan = new DocumentRenamePlan();
        var destinations = new HashSet<string>(Paths);
        void Add(string source, string target, bool copy)
        {
            if (string.IsNullOrWhiteSpace(target) || Paths.Equals(target, source)
                || !Paths.Equals(Path.GetDirectoryName(source), Path.GetDirectoryName(target))
                || !Paths.Equals(Path.GetExtension(source), Path.GetExtension(target))
                || plan.Moves.ContainsKey(source) || plan.Copies.ContainsKey(source) || !destinations.Add(target))
                throw new InvalidOperationException("改名结果冲突，请核对模型和配图目标：" + Path.GetFileName(source));
            (copy ? plan.Copies : plan.Moves).Add(source, target);
            plan.Observed.Add(source);
            if (!copy) plan.Writes.Add(source);
        }

        foreach (var item in decisions)
        {
            var copy = item.CopyParentPath != null;
            var block = copy ? item.CopyBlockReason : item.GlobalBlockReason;
            if (!string.IsNullOrWhiteSpace(block)) throw new InvalidOperationException(block);
            if (copy && !item.ParentPaths.Contains(item.CopyParentPath, Paths))
                throw new InvalidOperationException("另存替换必须指定已核实的直接父装配。");
            Add(item.SourcePath, item.TargetPath, copy);
            if (!copy && item.RenameDrawingPath != null)
                Add(item.RenameDrawingPath, item.RenameDrawingTargetPath, false);

            var owners = new HashSet<string>(item.ParentPaths.Concat(item.DrawingPaths).Concat(item.OtherReferencePaths), Paths);
            if (item.RenameDrawingPath != null && !owners.Contains(item.RenameDrawingPath))
                throw new InvalidOperationException("配套工程图未引用该模型，请重新核实。");
            foreach (var owner in owners)
            {
                if (!references.TryGetValue(owner, out var saved))
                    throw new InvalidOperationException("未核实引用图档：" + Path.GetFileName(owner));
                var keys = saved.Where(p => Paths.Equals(p.Value, item.SourcePath)).Select(p => p.Key).ToArray();
                if (keys.Length == 0) throw new InvalidOperationException("原引用已经变化：" + Path.GetFileName(owner));
                plan.Observed.Add(owner);
                if (copy && !Paths.Equals(owner, item.CopyParentPath)) continue;
                plan.Writes.Add(owner);
                if (!plan.Replacements.TryGetValue(owner, out var changes))
                    plan.Replacements.Add(owner, changes = new Dictionary<string, string>(Paths));
                foreach (var key in keys) changes.Add(key, item.TargetPath);
            }
        }
        if (destinations.Overlaps(plan.Observed))
            throw new InvalidOperationException("改名目标与原文件冲突，请使用尚未占用的新名称。");
        if (destinations.Select(Path.GetFileName).Distinct(Paths).Count() != destinations.Count)
            throw new InvalidOperationException("同一批图档的新文件名重复，可能导致装配引用串件，请换用不同名称。");
        // A missing dependency already pointing at a destination would silently
        // attach to the new file even when its owner was not selected for editing.
        foreach (var entry in references)
        {
            if (destinations.Overlaps(entry.Value.Keys) || destinations.Overlaps(entry.Value.Values))
                throw new InvalidOperationException("其他引用已使用该目标路径，请更换新名称：" + entry.Key);
            if (!plan.Replacements.TryGetValue(entry.Key, out var replacements)) continue;
            var names = new HashSet<string>(replacements.Values.Select(Path.GetFileName), Paths);
            if (entry.Value.Any(link => !replacements.ContainsKey(link.Key) && names.Contains(Path.GetFileName(link.Value))))
                throw new InvalidOperationException("同一图档已引用其他目录的同名文件，请更换新名称：" + entry.Key);
        }
        if (plan.Writes.Overlaps(plan.Copies.Keys))
            throw new InvalidOperationException("同一批次还会修改另存所要保留的原件。请先单独另存替换，再处理其他改名。");
        return plan;
    }

    internal void VerifyReferences(string originalOwner, IEnumerable<string> before, IEnumerable<string> after)
    {
        Replacements.TryGetValue(originalOwner, out var changes);
        var expected = before.Select(p => changes != null && changes.TryGetValue(p, out var next) ? next : p);
        if (!new HashSet<string>(expected, Paths).SetEquals(after))
            throw new InvalidOperationException("引用读回结果与确认范围不一致：" + Path.GetFileName(originalOwner));
    }
}
