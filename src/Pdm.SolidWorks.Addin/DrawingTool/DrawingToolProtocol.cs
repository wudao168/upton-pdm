#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static class DrawingToolProtocol
{
    internal const string Permission = "design-tools.use";
    internal const string MissingPropertyLabel = "图签属性待复核";

    internal static string StopStatus(string? status,TimeSpan elapsed)
    {
        var step = string.IsNullOrWhiteSpace(status) ? "当前步骤" : status!.Split('·')[0].Trim();
        return $"已请求停止，已等待 {(long)elapsed.TotalSeconds} 秒 · {step}";
    }

    internal static bool IsPart(string path) => HasExtension(path, ".sldprt");
    internal static bool IsSource(string path) => IsPart(path) || IsAssembly(path);
    internal static bool IsAssembly(string path) => HasExtension(path, ".sldasm");
    internal static bool IsDrawing(string path) => HasExtension(path, ".slddrw");
    internal static bool MatchesType(string path, DrawingFileType type) => type switch
    {
        DrawingFileType.All => true,
        DrawingFileType.Assembly => IsAssembly(path),
        DrawingFileType.Part => IsPart(path),
        DrawingFileType.Drawing => IsDrawing(path),
        _ => false
    };
    internal static bool HasExtension(string? path, string extension) =>
        string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);

    private static Mutex OpenPublishGate(string directory)
    {
        // 同机同目录共用一个互斥量，不在业务目录创建锁文件。
        var key = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        using var sha = System.Security.Cryptography.SHA256.Create();
        var digest = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(key))).Replace("-", "");
        return new Mutex(false, @"Global\UPLM.DrawingPublish." + digest);
    }

    internal static string? CommitDrawing(string temporaryPath, string preferredPath, bool skipSameName, Func<string,bool>? inUse=null)
    {
        preferredPath = Path.GetFullPath(preferredPath);
        var directory = Path.GetDirectoryName(preferredPath) ?? throw new ArgumentException("Expected a drawing file path.", nameof(preferredPath));
        var name = Path.GetFileNameWithoutExtension(preferredPath);
        var extension = Path.GetExtension(preferredPath);
        using var publishGate = OpenPublishGate(directory);
        for (var number = 1; ; number++)
        {
            var destination = number == 1 ? preferredPath : Path.Combine(directory, name + " (" + number + ")" + extension);
            if(inUse?.Invoke(destination)==true || File.Exists(destination))
            {
                if(skipSameName) return null;
                continue;
            }
            try
            {
                // 宿主占用查询留在锁外。前一进程异常退出后也必须重新核实目标。
                try { publishGate.WaitOne(); } catch (AbandonedMutexException) { }
                try
                {
                    if (File.Exists(destination))
                    {
                        if (skipSameName) return null;
                        continue;
                    }
                    File.Move(temporaryPath, destination);
                    return destination;
                }
                finally { publishGate.ReleaseMutex(); }
            }
            catch (IOException) when (File.Exists(destination))
            {
                if (skipSameName) return null;
            }
        }
    }
}

internal class DrawingToolException : InvalidOperationException
{
    internal DrawingToolException(string message,Exception? cause=null) : base(message,cause) { }
}

internal sealed class DrawingAnnotationFallback : DrawingToolException
{
    internal DrawingAnnotationFallback(string message,Exception? cause=null) : base(message,cause) { }
}

internal enum DrawingSetupFile { Template, BackupTemplate }

internal sealed class DrawingToolRequest
{
    public string Operation { get; set; } = "";
    public DrawingToolOptions? Options { get; set; }
    public DrawingToolInput[] Files { get; set; } = Array.Empty<DrawingToolInput>();
    internal bool StartNewDrawingBatch { get; set; }
    internal Func<DrawingToolInput, bool>? ConfirmActivePart { get; set; }
    internal bool DrawingBatchStarted { get; set; }
    internal bool? CanContinueDrawingBatch { get; set; }
    internal string? DrawingBatchKey { get; set; }
    internal string? DrawingBatchDocument { get; set; }
}

internal sealed class DrawingToolOptions
{
    public string Name { get; set; } = "默认方案";
    public string? Template { get; set; }
    public string? BackupTemplate { get; set; }
    internal Func<string,string,string>? TitleMapping { get; set; }
    internal bool UsingBackup { get; private set; }
    internal string? TemplateNotice => UsingBackup
        ? "T09 主模板不可用，本批使用方案指定的备用企业模板 " + Template + "。请核对正式模板路径。"
        : null;
    internal bool? ExplicitProjection => Projection=="第一角" ? true : Projection=="第三角" ? false : null;
    public string Projection { get; set; } = "模板";
    public string Scale { get; set; } = "自动适配";
    public string? DraftingStandard { get; set; }
    public bool AutoLayout { get; set; } = true;
    // 兼容未包含该项的既有方案。仅控制新图出图资格，不修改模型分类。
    public bool IgnoreDrawingClassification { get; set; }
    public bool AutoDimension { get; set; } = true;
    public string HoleAnnotationMode { get; set; } = "自动";
    internal string EffectiveHoleMode => HoleAnnotationMode is "孔表" or "尺寸链" ? HoleAnnotationMode : "自动";
    public bool Isometric { get; set; } = true;
    public bool ImportDimensions { get; set; }
    // 沿用旧方案的标注字段。关闭标注后只记住下次启用的方式，不允许据此导入尺寸。
    public bool RestoreImportOnly { get; set; }
    internal bool AnnotationsEnabled => AutoDimension || ImportDimensions;
    internal bool ImportOnly => !AutoDimension && (ImportDimensions || RestoreImportOnly);

    internal DrawingToolOptions ForManualAnnotation()
    {
        var options=(DrawingToolOptions)MemberwiseClone();
        options.AutoDimension=false;
        options.ImportDimensions=false;
        options.CheckAfter=false;
        return options;
    }

    // T08、T09 只变更批次副本，不回写方案。历史图缺少参考模板时继续只读核对。
    internal async Task<DrawingToolOptions> PrepareFilesAsync(string? systemTemplate,
        bool generating, Action<string> diagnostic, CancellationToken stop)
    {
        var batch = (DrawingToolOptions)MemberwiseClone();
        static string Clean(string? value) => (value ?? "").Trim().Trim('"').Trim();
        batch.Template = Clean(string.IsNullOrWhiteSpace(Template) ? systemTemplate : Template);
        batch.BackupTemplate = Clean(BackupTemplate);
        await Task.Run(() =>
        {
            var problem = ReadProblem(batch.Template, ".drwdot");
            if (problem == null) return;
            diagnostic("主模板 · " + batch.Template + " · " + problem);
            stop.ThrowIfCancellationRequested();
            if (!batch.TryBackup(diagnostic)) batch.Template = null;
        }, stop);
        stop.ThrowIfCancellationRequested();
        if (generating && batch.Template == null)
            throw new DrawingToolException("工程图主模板不可用，且无有效的备用企业模板。请在「更多设置」中指定可读取的工程图模板。");
        if (!string.IsNullOrWhiteSpace(DraftingStandard))
            diagnostic("SW29 本次沿用工程图模板，未另行加载旧方案的制图标准。");
        batch.DraftingStandard=null;
        return batch;
    }

    internal bool TryBackup(Action<string> diagnostic)
    {
        var path = BackupTemplate;
        if (UsingBackup || string.IsNullOrWhiteSpace(path) ||
            string.Equals(Template, path, StringComparison.OrdinalIgnoreCase)) return false;
        var problem = ReadProblem(path!, ".drwdot");
        if (problem != null)
        {
            diagnostic("备用模板 · " + path + " · " + problem);
            return false;
        }
        diagnostic("T09 主模板不可用 · " + Template + " · 启用指定备用企业模板 " + path);
        Template = path;
        UsingBackup = true;
        return true;
    }

    private static string? ReadProblem(string path, string extension)
    {
        try
        {
            if (!(path.StartsWith(@"\\", StringComparison.Ordinal) ||
                (path.Length >= 3 && path[1]==':' && (path[2]=='\\' || path[2]=='/'))) ||
                !DrawingToolProtocol.HasExtension(path, extension)) return "路径或扩展名无效";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length > 0 ? null : "文件为空";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException) { return e.ToString(); }
    }
    public bool CheckAfter { get; set; } = true;
    // RV01 只改变新方案和未设置字段的默认值，保留已保存的另存选择。
    public bool SkipSameName { get; set; } = true;
}

internal sealed class DrawingToolInput
{
    public string Path { get; set; } = "";
    public string? Configuration { get; set; }
    // 冲突任务也写入续做记录，不得在恢复时用第一个配置或活动配置代替。
    public string[]? ConfigurationChoices { get; set; }
    internal bool NeedsChoice => ConfigurationChoices is { Length: > 0 } || string.IsNullOrWhiteSpace(Configuration);
    internal string SelectionHint => ConfigurationChoices is { Length: > 0 } choices
        ? "请在「选择图档」中仅勾选一个配置的实例。当前配置为 " + string.Join("、",choices.Select(c=>string.IsNullOrWhiteSpace(c)?"（未读取）":c)) + "。"
        : "未读取到引用配置，请重新打开「选择图档」并选择配置。";

    internal static DrawingToolInput FromSelection(IGrouping<string,DrawingToolModel> group)
    {
        var names=group.Select(m=>m.Configuration??"").Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n=>n,StringComparer.OrdinalIgnoreCase).ToArray();
        return names.Length==1 && !string.IsNullOrWhiteSpace(names[0])
            ? new DrawingToolInput { Path=group.Key, Configuration=names[0] }
            : new DrawingToolInput { Path=group.Key, ConfigurationChoices=names };
    }

    internal DrawingToolEvent PendingChoice() => new DrawingToolEvent
        { Kind="item", Path=Path, Status="configuration", Message=SelectionHint };
}

internal enum DrawingFileType { All, Assembly, Part, Drawing }
internal enum DrawingPartClassification { NonStandard = 1, Standard, Unclassified, Other, Purchased, Modified, Unreadable, ComponentDrawing, Virtual }

internal sealed class DrawingToolModel
{
    public string Path { get; set; } = "";
    public string? Configuration { get; set; }
    public DrawingPartClassification Classification { get; set; } = DrawingPartClassification.Unclassified;
    internal bool ClassificationRead { get; set; }
    internal DrawingFileType? NativeFileType { get; set; }
    internal DrawingPartClassification[] ReferencedClassifications { get; set; } = Array.Empty<DrawingPartClassification>();
    public DrawingToolModel[] Children { get; set; } = Array.Empty<DrawingToolModel>();
    public string? Warning { get; set; }

    internal bool MatchesType(DrawingFileType type) =>
        NativeFileType is DrawingFileType actual && type != DrawingFileType.All ? type == actual : DrawingToolProtocol.MatchesType(Path, type);

    internal bool MatchesClassifications(ISet<DrawingPartClassification> classifications) =>
        classifications.Count == 0 || (DrawingToolProtocol.IsDrawing(Path)
            ? ReferencedClassifications.Any(classifications.Contains)
            : classifications.Contains(Classification));
}

internal sealed class DrawingToolEvent
{
    // 生成只报告落盘结果。旧批次的 warning、incomplete 都是在提交文件后记录的。
    // Q34 只向本机续做记录传递已经核实的标量，不把权限或原生对象写入日志。
    internal string? SkipReason = null, SourceVersion = null, OutputVersion = null, VerifiedSource = null, VerifiedConfiguration = null;
    internal System.Collections.Generic.Dictionary<string,string>? Components = null;
    internal static bool WrittenStatus(string? status) => status is "success" or "warning" or "incomplete";
    internal static bool CanContinueGeneration(string? status,string? skipReason) =>
        !WrittenStatus(status) && status!="configuration" && (status!="skipped" || skipReason=="unreadable");
    internal bool NeedsReview => Kind == "item" && Status == "review";
    internal bool Succeeded => Kind == "item" && (WrittenStatus(Status) || NeedsReview);
    internal string ResultCaption => Status=="configuration" ? "待选配置" : CanOpenGenerated ? "已生成" : NeedsReview ? "待复核" : Succeeded ? "成功" : Status == "skipped" ? "已跳过" : "失败";
    internal bool CanOpenGenerated => Kind=="item" && WrittenStatus(Status) && DrawingToolProtocol.IsSource(Path ?? "") &&
        DrawingToolProtocol.IsDrawing(Output ?? "") && System.IO.Path.IsPathRooted(Output);

    internal static DrawingToolEvent CheckedDrawing(string source, string[] findings) => new DrawingToolEvent
    {
        Kind = "item", Status = findings.Length == 0 ? "success" : "review", Output = source, Findings = findings,
        Message = findings.Length == 0 ? "图纸检查完成，未发现问题。" : $"图纸检查完成，共 {findings.Length} 项待复核。原图未修改。"
    };

    public string Kind { get; set; } = "";
    public string? Path { get; set; }
    public string? Status { get; set; }
    public string? Message { get; set; }
    public string? Output { get; set; }
    public string[] Coverage { get; set; } = Array.Empty<string>();
    public string[] Findings { get; set; } = Array.Empty<string>();
    public DrawingToolModel? Model { get; set; }
    public string? DefaultTemplate { get; set; }
    public int Completed { get; set; }
    public int Total { get; set; }
    public long ElapsedMilliseconds { get; set; }
}
