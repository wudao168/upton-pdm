#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static class DrawingToolProtocol
{
    internal const string Permission = "design-tools.use";

    internal static bool IsPart(string path) => HasExtension(path, ".sldprt");
    internal static bool IsAssembly(string path) => HasExtension(path, ".sldasm");
    internal static bool IsDrawing(string path) => HasExtension(path, ".slddrw");
    internal static bool HasExtension(string? path, string extension) =>
        string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);

    internal static string? CommitDrawing(string temporaryPath, string preferredPath, bool skipSameName)
    {
        preferredPath = Path.GetFullPath(preferredPath);
        var directory = Path.GetDirectoryName(preferredPath) ?? throw new ArgumentException("Expected a drawing file path.", nameof(preferredPath));
        var name = Path.GetFileNameWithoutExtension(preferredPath);
        var extension = Path.GetExtension(preferredPath);
        for (var number = 1; ; number++)
        {
            var destination = number == 1 ? preferredPath : Path.Combine(directory, name + " (" + number + ")" + extension);
            try
            {
                File.Move(temporaryPath, destination);
                return destination;
            }
            catch (IOException) when (File.Exists(destination))
            {
                if (skipSameName) return null;
            }
        }
    }
}

internal sealed class DrawingToolException : InvalidOperationException
{
    internal DrawingToolException(string message) : base(message) { }
}

internal enum DrawingSetupFile { Template, DraftingStandard }

internal sealed class DrawingToolRequest
{
    internal Func<DrawingSetupFile,string?>? SelectReplacement { get; set; }
    public string Operation { get; set; } = "";
    public DrawingToolOptions? Options { get; set; }
    public DrawingToolInput[] Files { get; set; } = Array.Empty<DrawingToolInput>();
}

internal sealed class DrawingToolOptions
{
    public string Name { get; set; } = "默认方案";
    public string? Template { get; set; }
    public string Projection { get; set; } = "模板";
    public string Scale { get; set; } = "自动适配";
    public string? DraftingStandard { get; set; }
    public bool AutoLayout { get; set; } = true;
    public bool AutoDimension { get; set; } = true;
    public bool Isometric { get; set; } = true;
    public bool ImportDimensions { get; set; }
    // 沿用旧方案的标注字段。关闭标注后只记住下次启用的方式，不允许据此导入尺寸。
    public bool RestoreImportOnly { get; set; }
    internal bool AnnotationsEnabled => AutoDimension || ImportDimensions;
    internal bool ImportOnly => !AutoDimension && (ImportDimensions || RestoreImportOnly);

    // 文件探测在工作线程执行，返回窗格上下文后才允许选择替代文件。一次预检供整批复用。
    internal async Task<DrawingToolOptions> PrepareFilesAsync(string? systemTemplate,
        Func<DrawingSetupFile,string?>? choose, Action<string> diagnostic, CancellationToken stop)
    {
        var batch = (DrawingToolOptions)MemberwiseClone();
        var requested = string.IsNullOrWhiteSpace(Template) ? systemTemplate : Template;
        batch.Template = await Resolve(DrawingSetupFile.Template, requested, ".drwdot", "工程图模板");
        if (!string.IsNullOrWhiteSpace(DraftingStandard))
            batch.DraftingStandard = await Resolve(DrawingSetupFile.DraftingStandard, DraftingStandard, ".sldstd", "制图标准");

        return batch;

        async Task<string> Resolve(DrawingSetupFile kind, string? value, string extension, string label)
        {
            for (var attempt = 0; ; attempt++)
            {
                stop.ThrowIfCancellationRequested();
                var path = (value ?? "").Trim().Trim('"').Trim();
                var problem = await Task.Run(() => ReadProblem(path, extension), stop);
                stop.ThrowIfCancellationRequested();
                if (problem == null) return path;
                diagnostic(label + " · " + path + " · " + problem);
                if (attempt != 0 || choose == null)
                    throw new DrawingToolException(label + "不可用，请浏览选择 " + extension + " 文件。");
                value = choose(kind);
                if (string.IsNullOrWhiteSpace(value)) throw new OperationCanceledException(stop);
            }
        }
    }

    private static string? ReadProblem(string path, string extension)
    {
        try
        {
            if (!Path.IsPathRooted(path) || !DrawingToolProtocol.HasExtension(path, extension)) return "路径或扩展名无效";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length > 0 ? null : "文件为空";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException) { return e.ToString(); }
    }
    public bool CheckAfter { get; set; } = true;
    public bool SkipSameName { get; set; }
}

internal sealed class DrawingToolInput
{
    public string Path { get; set; } = "";
    public string? Configuration { get; set; }
}

internal enum DrawingPartClassification { NonStandard = 1, Standard, Unclassified, Other }

internal sealed class DrawingToolModel
{
    public string Path { get; set; } = "";
    public string? Configuration { get; set; }
    public DrawingPartClassification Classification { get; set; } = DrawingPartClassification.Unclassified;
    public DrawingToolModel[] Children { get; set; } = Array.Empty<DrawingToolModel>();
    public string? Warning { get; set; }
}

internal sealed class DrawingToolEvent
{
    // 自检意见在详情中展示，不改变成功写出或成功完成检查的执行结果。
    internal bool Succeeded => Kind == "item" && (Status == "success" || Status == "warning");
    internal string ResultCaption => Succeeded ? "成功" : Status == "skipped" ? "已跳过" : "失败";

    public string Kind { get; set; } = "";
    public string? Path { get; set; }
    public string? Status { get; set; }
    public string? Message { get; set; }
    public string? Output { get; set; }
    public string[] Findings { get; set; } = Array.Empty<string>();
    public DrawingToolModel? Model { get; set; }
    public string? DefaultTemplate { get; set; }
    public int Completed { get; set; }
    public int Total { get; set; }
    public long ElapsedMilliseconds { get; set; }
}
