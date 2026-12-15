using Upton.Pdm.SolidWorks.Drawing;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingToolOutputTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("drawing-tool-test-").FullName;

    [Theory]
    [InlineData("item", "success", true, "成功")]
    [InlineData("item", "warning", true, "成功")]
    [InlineData("item", "failed", false, "失败")]
    [InlineData("item", "skipped", false, "已跳过")]
    [InlineData("error", "warning", false, "失败")]
    public void ResultStatusSeparatesCompletedWorkFromReviewFindings(string kind, string status, bool ok, string caption)
    {
        var item = new DrawingToolEvent { Kind = kind, Status = status, Findings = new[] { "复核图签" } };
        Assert.Equal(ok, item.Succeeded);
        Assert.Equal(caption, item.ResultCaption);
        Assert.Equal("复核图签", Assert.Single(item.Findings));
    }

    [Fact]
    public async Task MissingSystemTemplateCanBeReplacedOnceWithoutChangingThePreset()
    {
        var missing = Path.Combine(directory, "离线", "工程图.drwdot");
        var local = Create("工程图.drwdot", "user choice");
        var options = new DrawingToolOptions();
        var requests = new List<DrawingSetupFile>();
        var diagnostic = new List<string>();
        var batch = await options.PrepareFilesAsync(missing, kind => { requests.Add(kind); return local; },
            diagnostic.Add, CancellationToken.None);
        Assert.Equal(DrawingSetupFile.Template, Assert.Single(requests));
        Assert.Contains(missing, Assert.Single(diagnostic));
        Assert.Equal(local, batch.Template);
        Assert.Null(batch.DraftingStandard);
        Assert.Null(options.Template);
        var changed = Create("新系统模板.DRWDOT", "changed");
        Assert.Equal(changed, (await options.PrepareFilesAsync(changed, null, diagnostic.Add, default)).Template);
    }

    [Fact]
    public async Task BrokenExplicitTemplateDoesNotSilentlySwitchToSystemOrOtherFile()
    {
        var system = Create("系统.drwdot", "existing");
        var custom = Create("自定义.drwdot", "");
        var options = new DrawingToolOptions { Template = custom };
        var exception = await Assert.ThrowsAsync<DrawingToolException>(() =>
            options.PrepareFilesAsync(system, null, _ => {}, default));
        Assert.Contains("工程图模板", exception.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            options.PrepareFilesAsync(system, _ => null, _ => {}, default));
        File.WriteAllText(custom, "retry");
        var batch = await options.PrepareFilesAsync(system, _ => throw new InvalidOperationException(), _ => {}, default);
        Assert.Equal(custom, batch.Template);
    }

    [Fact]
    public async Task OnlySpecifiedExternalStandardNeedsASeparateFile()
    {
        var template = Create("模板.drwdot", "custom");
        var standard = Create("格式.sldstd", "standard");
        var options = new DrawingToolOptions { Template = " \"" + template + "\" ", DraftingStandard = template };
        var attempts = 0;
        var batch = await options.PrepareFilesAsync(null, kind =>
        {
            attempts++;
            Assert.Equal(DrawingSetupFile.DraftingStandard, kind);
            return standard;
        }, _ => {}, default);
        Assert.Equal(1, attempts);
        Assert.Equal(template, batch.Template);
        Assert.Equal(standard, batch.DraftingStandard);
        Assert.Equal(template, options.DraftingStandard);
    }

    [Fact]
    public async Task CancelledPreflightDoesNotPromptAndInvalidReplacementDoesNotLoop()
    {
        var options = new DrawingToolOptions();
        var attempts = 0;
        string Choose(DrawingSetupFile kind) { attempts++; return Create("错误.slddrw", "not a template"); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            options.PrepareFilesAsync(null, Choose, _ => {}, new CancellationToken(true)));
        Assert.Equal(0, attempts);
        await Assert.ThrowsAsync<DrawingToolException>(() => options.PrepareFilesAsync(null, Choose, _ => {}, default));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void SkipLeavesExistingBytesAndUncommittedCandidateIntact()
    {
        var final = Create("支架.SLDDRW", "original");
        var stage = Create(".stage.SLDDRW", "candidate");

        Assert.Null(DrawingToolProtocol.CommitDrawing(stage, final, true));
        Assert.Equal("original", File.ReadAllText(final));
        Assert.Equal("candidate", File.ReadAllText(stage));
    }

    [Fact]
    public async Task ConcurrentBatchesPublishDistinctFilesWithoutOverwriting()
    {
        var final = Create("支架.SLDDRW", "original");
        var names = Enumerable.Range(1, 40).Select(index => Create($".{index}.SLDDRW", index.ToString())).ToArray();
        var outputs = await Task.WhenAll(names.Select(stage => Task.Run(() => DrawingToolProtocol.CommitDrawing(stage, final, false))));

        Assert.Equal(names.Length, outputs.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("original", File.ReadAllText(final));
        Assert.Equal(Enumerable.Range(1, 40).ToArray(), outputs.Select(file => int.Parse(File.ReadAllText(Assert.IsType<string>(file)))).Order().ToArray());
        Assert.Contains(Path.Combine(directory, "支架 (2).SLDDRW"), outputs);
    }

    private string Create(string name, string text)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, text);
        return path;
    }

    public void Dispose() => Directory.Delete(directory, true);
}
