#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Upton.Pdm.SolidWorks;

// SW stores a template name in the document and resolves it using its own file locations.
internal static class NativePropertyCardCatalog
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static string[] Discover(string locations, Action<Exception>? onError)
    {
        var files = new List<string>();
        var visited = new HashSet<string>(Names);
        foreach (var entry in (locations ?? "").Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var folder = entry.Trim().Trim('"');
                if (!Path.IsPathRooted(folder)) continue;
                folder = Path.GetFullPath(folder);
                if (!visited.Add(folder)) continue;
                foreach (var path in Directory.GetFiles(folder, "*", SearchOption.TopDirectoryOnly))
                {
                    var ext = Path.GetExtension(path);
                    if (Names.Equals(ext, ".prtprp") || Names.Equals(ext, ".asmprp") || Names.Equals(ext, ".drwprp"))
                        files.Add(path);
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException
                || error is ArgumentException || error is NotSupportedException || error is System.Security.SecurityException)
            {
                onError?.Invoke(error);
            }
        }
        // 同名且逐字节一致的文件才可按 SW 搜索顺序折叠。冲突路径全部保留给提示，
        // 读取和设置均不得用裸文件名替代实际内容核对。
        var result = new List<string>();
        foreach (var group in files.GroupBy(path => Path.GetFileName(path), Names))
        {
            var paths = group.Distinct(Names).ToArray();
            if (paths.Length == 1) { result.Add(paths[0]); continue; }
            try
            {
                var first = File.ReadAllBytes(paths[0]);
                if (paths.Skip(1).All(path => first.SequenceEqual(File.ReadAllBytes(path))))
                {
                    result.Add(paths[0]);
                    continue;
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException
                || error is NotSupportedException || error is System.Security.SecurityException)
            {
                onError?.Invoke(error);
            }
            result.AddRange(paths);
        }
        return result.ToArray();
    }

    internal static string? Conflict(IReadOnlyList<string> candidates, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var name = Path.GetFileName(reference);
        var paths = candidates.Where(p => Names.Equals(Path.GetFileName(p), name)).Distinct(Names).ToArray();
        return paths.Length < 2 ? null : "同名属性卡内容不一致或未能读全，已保留原属性卡和全部属性。请核对以下文件后重新读取。\r\n"
            + string.Join("\r\n", paths);
    }

    internal static string? Resolve(IReadOnlyList<string> candidates, string reference)
    {
        if (candidates == null || candidates.Count == 0) return null;
        if (string.IsNullOrWhiteSpace(reference)) return candidates.Count == 1 ? candidates[0] : null;
        var name = reference.Trim();
        if (Conflict(candidates, name) != null) return null;
        return candidates.FirstOrDefault(path => Names.Equals(path, name) || Names.Equals(Path.GetFileName(path), name));
    }

    internal static bool Matches(string selectedPath, string readBack)
    {
        return !string.IsNullOrWhiteSpace(selectedPath) && !string.IsNullOrWhiteSpace(readBack)
            && (Names.Equals(selectedPath, readBack.Trim()) || Names.Equals(Path.GetFileName(selectedPath), readBack.Trim()));
    }
}
