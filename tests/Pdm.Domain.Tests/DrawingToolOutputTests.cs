using Upton.Pdm.SolidWorks.Drawing;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingToolOutputTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("drawing-tool-test-").FullName;

    [Theory]
    [InlineData(null, 0, "已请求停止，已等待 0 秒 · 当前步骤")]
    [InlineData("正在读取倒角轮廓 · 倒角2 · 工程图视图1 · 零件.SLDPRT", 1825, "已请求停止，已等待 1825 秒 · 正在读取倒角轮廓")]
    [InlineData("正在释放独立出图会话", 12, "已请求停止，已等待 12 秒 · 正在释放独立出图会话")]
    public void StopRequestShowsPendingNativeStageUntilReturned(string? status, int seconds, string expected)
    {
        Assert.Equal(expected, DrawingToolProtocol.StopStatus(status, TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData("根.SLDASM", true, false)]
    [InlineData("目录.SLDASM/销.SldPrt", false, true)]
    [InlineData("装配.sldasm", true, false)]
    [InlineData("PRT.sldasm.bak", false, false)]
    [InlineData("ASM.SLDDRW", false, false)]
    public void DrawingPickerFiltersOnlyByNativeExtension(string path, bool assembly, bool part)
    {
        Assert.True(DrawingToolProtocol.MatchesType(path, DrawingFileType.All));
        Assert.Equal(assembly, DrawingToolProtocol.MatchesType(path, DrawingFileType.Assembly));
        Assert.Equal(part, DrawingToolProtocol.MatchesType(path, DrawingFileType.Part));
    }

    [Theory]
    [InlineData("item", "success", true, "成功")]
    [InlineData("item", "warning", true, "成功")]
    [InlineData("item", "review", true, "待复核")]
    [InlineData("item", "incomplete", true, "成功")]
    [InlineData("item", "failed", false, "失败")]
    [InlineData("item", "skipped", false, "已跳过")]
    [InlineData("error", "warning", false, "失败")]
    public void ResultStatusSeparatesCompletedWorkFromReviewFindings(string kind, string status, bool ok, string caption)
    {
        var item = new DrawingToolEvent { Kind = kind, Status = status, Findings = new[] { "复核图签" } };
        Assert.Equal(ok, item.Succeeded);
        Assert.Equal(caption, item.ResultCaption);
        Assert.Equal(status is "success" or "warning" or "incomplete", DrawingToolEvent.WrittenStatus(status));
        Assert.Equal(kind == "item" && status == "review", item.NeedsReview);
        Assert.Equal("复核图签", Assert.Single(item.Findings));
    }

    [Fact]
    public void ReadOnlyCheckSeparatesFrameDifferencesFromExecutionErrors()
    {
        var source = Path.Combine(directory, "历史图.SLDDRW");
        var findings = new[] { "图幅与模板不同", "模型引用缺失" };
        var item = DrawingToolEvent.CheckedDrawing(source, findings);
        item.Path = source;
        Assert.Equal("待复核", item.ResultCaption);
        Assert.Equal(findings, item.Findings);
        Assert.Equal(source, item.Output);
        Assert.False(item.CanOpenGenerated);
        Assert.Equal("成功", DrawingToolEvent.CheckedDrawing(source, []).ResultCaption);
    }

    [Theory]
    [InlineData("success", true)]
    [InlineData("warning", true)]
    [InlineData("incomplete", true)]
    [InlineData("failed", false)]
    [InlineData("skipped", false)]
    public void OpenButtonRequiresGeneratedDrawingAndUsesCommittedPath(string status, bool visible)
    {
        var item = new DrawingToolEvent { Kind = "item", Path = "零件.SLDPRT", Status = status };
        Assert.False(item.CanOpenGenerated);
        item.Output = Path.Combine(directory, "零件 (2).SLDDRW");
        Assert.Equal(visible, item.CanOpenGenerated);
        if (visible) Assert.Equal("已生成", item.ResultCaption);
        item.Output = Path.Combine(directory, "零件.SLDPRT");
        Assert.False(item.CanOpenGenerated);
    }

    [Fact]
    public async Task MissingSystemTemplateUsesOnlyTheConfiguredBackup()
    {
        var missing = Path.Combine(directory, "离线", "工程图.drwdot");
        var backup = Create("批准备用工程图.drwdot", "configured backup");
        var options = new DrawingToolOptions { BackupTemplate = backup };
        var diagnostic = new List<string>();
        var batch = await options.PrepareFilesAsync(missing, true, diagnostic.Add, CancellationToken.None);
        Assert.Contains(diagnostic, message => message.Contains(missing));
        Assert.Equal(backup, batch.Template);
        Assert.True(batch.UsingBackup);
        Assert.Null(batch.DraftingStandard);
        Assert.Null(options.Template);
        Assert.False(options.UsingBackup);

        var changed = Create("新系统模板.DRWDOT", "changed");
        Assert.Equal(changed, (await options.PrepareFilesAsync(changed, true, diagnostic.Add, default)).Template);
    }

    [Fact]
    public async Task BrokenExplicitTemplateDoesNotSilentlySwitchToSystemOrOtherFile()
    {
        var system = Create("系统.drwdot", "existing");
        var custom = Create("自定义.drwdot", "");
        var options = new DrawingToolOptions { Template = custom };
        var exception = await Assert.ThrowsAsync<DrawingToolException>(() =>
            options.PrepareFilesAsync(system, true, _ => {}, default));
        Assert.Contains("工程图模板", exception.Message);
        // 只读自检在没有参考模板时仍可核实图档自身。
        Assert.Null((await options.PrepareFilesAsync(system, false, _ => {}, default)).Template);
        File.WriteAllText(custom, "retry");
        var batch = await options.PrepareFilesAsync(system, true, _ => {}, default);
        Assert.Equal(custom, batch.Template);
    }

    [Fact]
    public async Task OldPlanCannotOverrideTheTemplateWithAnExternalStandard()
    {
        var template = Create("模板.drwdot", "custom");
        var options = new DrawingToolOptions { Template = " \"" + template + "\" ", DraftingStandard = template };
        var batch = await options.PrepareFilesAsync(null, true, _ => {}, default);
        Assert.Equal(template, batch.Template);
        Assert.Null(batch.DraftingStandard);
        Assert.Equal(template, options.DraftingStandard);
    }

    [Fact]
    public async Task CancelledPreflightAndInvalidBackupDoNotMutateThePreset()
    {
        var invalid = Create("错误.slddrw", "not a template");
        var options = new DrawingToolOptions { BackupTemplate = invalid };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            options.PrepareFilesAsync(null, true, _ => {}, new CancellationToken(true)));
        await Assert.ThrowsAsync<DrawingToolException>(() => options.PrepareFilesAsync(null, true, _ => {}, default));
        Assert.False(options.UsingBackup);
        Assert.Equal(invalid, options.BackupTemplate);
        Assert.Null(options.Template);
    }

    [Fact]
    public void ChecklistSeparatesUnverifiedFromMissingAndRejectsLostEvidence()
    {
        var ledger = new DrawingCoverage();
        ledger.Set("DC03 孔口公差",null);
        ledger.Set("DC04 双孔中心距",true);
        Assert.Empty(ledger.Missing);
        ledger.Reconcile(new[]{"DC04 双孔中心距","DC04 两端总宽"});
        Assert.Equal("DC04 两端总宽",Assert.Single(ledger.Missing));
        var findings=new List<string>{"图签属性空值"};
        ledger.Finish(findings);
        Assert.Contains("尺寸不完整 · DC04 两端总宽",findings);
        Assert.Contains("待核实 · DC03 孔口公差",ledger.Details());
        Assert.Contains("已覆盖 · DC04 双孔中心距",ledger.Details());
    }

    [Fact]
    public void IncompleteDrawingKeepsModelNameAndNormalCollisionPolicy()
    {
        var preferred = Path.Combine(directory,"双孔.01.SLDDRW");
        var output = DrawingToolProtocol.CommitDrawing(Create(".stage.SLDDRW","first"),preferred,false);
        var item = new DrawingToolEvent { Kind="item", Path="双孔.01.SLDPRT", Status="incomplete", Output=output };
        Assert.Equal(preferred,item.Output);
        Assert.Equal("已生成",item.ResultCaption);
        Assert.True(item.CanOpenGenerated);
        Assert.True(item.Succeeded);
        var next = DrawingToolProtocol.CommitDrawing(Create(".next.SLDDRW","next"),preferred,false);
        Assert.Equal(Path.Combine(directory,"双孔.01 (2).SLDDRW"),next);
        Assert.Equal("first",File.ReadAllText(preferred));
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
