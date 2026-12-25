using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using static Upton.Pdm.Domain.Tests.ArchiveBatchTests;

namespace Upton.Pdm.Domain.Tests;

public sealed class ArchiveDeferredBomTests
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
    }

    private readonly Clock clock = new();
    private readonly InMemoryPdmRepository repository;
    private readonly PdmWorkflowService workflow;

    public ArchiveDeferredBomTests()
    {
        repository = BusinessTestRepository.Create(clock);
        workflow = new PdmWorkflowService(repository, null!, null!, clock);
    }

    private async Task<ArchiveBatchReceipt> ArchiveAsync(string name, string unit = "件", bool secondPart = false)
    {
        var project = await repository.CreateProjectAsync(
            new("DEFER-" + name, "存档后更新物料清单", "admin", "vault", "release"), "admin", default);
        var session = Guid.NewGuid();
        var part = await Register(repository, project, name + "-PART", DocumentKind.Part, session);
        var assembly = await Register(repository, project, name + "-ROOT", DocumentKind.Assembly, session);
        var partCommit = Commit(project, part, Node(part), 'A') with
        {
            Properties = new Dictionary<string, string?>
            {
                ["物料分类"] = "非标件", ["图号"] = part.DrawingNumber, ["名称"] = part.Name, ["单位"] = unit,
                ["核实单位"] = "支"
            }
        };
        var root = Node(assembly) with { Children = [Node(part) with { Quantity = 3 }] };
        var files = new List<ArchiveBatchFile> { new(part.Id, partCommit) };
        if (secondPart)
        {
            var other = await Register(repository, project, name + "-OTHER", DocumentKind.Part, session);
            var commit = Commit(project, other, Node(other), 'C') with
            {
                Properties = new Dictionary<string, string?>
                {
                    ["物料分类"] = "非标件", ["图号"] = other.DrawingNumber, ["名称"] = other.Name, ["单位"] = unit
                }
            };
            files.Add(new(other.Id, commit));
            root = root with { Children = [.. root.Children, Node(other) with { Quantity = 4 }] };
        }
        files.Add(new(assembly.Id, ComponentRoot(project, assembly, root, 'B')));
        var receipt = await repository.CheckInBatchVersionsAsync(Guid.NewGuid(), name, "admin", session, files, default);
        Assert.True(receipt.FollowupPending);
        Assert.NotNull(await repository.GetLatestReferenceSnapshotAsync(project.Id, default));
        return receipt;
    }

    [Theory]
    [InlineData("10", false, "")]
    [InlineData("010", true, "010")]
    [InlineData("支", true, "010")]
    [InlineData(" PC ", true, "001")]
    [InlineData("米数待核实", false, "")]
    [InlineData("", false, "")]
    public void SourceUnitRequiresAnExactCodeOrAnEstablishedAlias(string value, bool accepted, string expected)
    {
        Assert.Equal(accepted, U9UnitCatalog.TryNormalizeBomUnit(value, out var normalized));
        Assert.Equal(expected, normalized);
        if (accepted) Assert.Equal(expected, U9UnitCatalog.NormalizeBomUnit(value));
        else Assert.Throws<PdmRuleException>(() => U9UnitCatalog.NormalizeBomUnit(value));
    }

    [Fact]
    public async Task InvalidSourceUnitKeepsReceiptRowsAndDraftUntilTheMappingIsCorrected()
    {
        var receipt = await ArchiveAsync("UNIT", "10");
        var projectId = receipt.ProjectId;
        var manual = new BomItem(Guid.NewGuid(), projectId, BomKind.Standard, 1, "MANUAL-UNIT", "已确认物料",
            4, "002", null, null, "A", true) { Source = "Manual", IsManuallyOverridden = true };
        await repository.ReplaceBomAsync(projectId, manual.Kind, [manual], default);
        var draft = await repository.SaveBomDraftAsync(projectId, manual.Kind, [manual], "admin", default);
        var before = Assert.Single((await repository.ReadArchiveBomSourceAsync(projectId, default)).Items);
        var claimed = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        var hint = "";
        await workflow.CompleteArchiveBatchFollowupsAsync([claimed], default, message => hint = message);
        Assert.Contains("待核实", hint);
        Assert.Contains("“10”", hint);
        var wait = Assert.IsType<ArchiveBomUnitWait>(await repository.FindArchiveBomUnitWaitAsync(projectId, default));
        Assert.Equal(hint, await ((IPdmRepository)repository).FindArchiveBomWarningAsync(projectId, default));
        var part = receipt.Results.Single(item => item.Document.Kind == DocumentKind.Part);
        Assert.Equal(part.Version!.Id, wait.SourceVersionId);
        Assert.Contains(part.Document.FileName, hint);
        Assert.Contains($"修订 {part.Version.Revision.Display}", hint);
        var safe = ArchiveBomUnitWait.Create((await repository.GetLatestReferenceSnapshotAsync(projectId, default))!,
            part.Document with { FileName = @"C:\机密\" + part.Document.FileName }, BomSourceVersionProperties.From(part.Version),
            "规格甲", "单位", "私有属性\n测试");
        Assert.Contains(part.Document.FileName, safe.Message);
        Assert.Contains("配置“规格甲”", safe.Message);
        Assert.DoesNotContain("机密", safe.Message);
        Assert.DoesNotContain("私有属性", safe.Message);
        Assert.Equal(part.Version.Sha256, wait.SourceSha256);
        Assert.Equal(part.Document.Id, wait.SourceDocumentId);
        Assert.Equal("单位", wait.UnitProperty);
        var actual = (await repository.FindArchiveBatchAsync(receipt.BatchId, default))!;
        Assert.True(actual.FollowupPending);
        Assert.Equal(wait.Message, actual.BomUpdateError);
        Assert.Equal(receipt.RequestHash, actual.RequestHash);
        Assert.Equal(receipt.Results, actual.Results);
        Assert.Equal(before, Assert.Single((await repository.ReadArchiveBomSourceAsync(projectId, default)).Items));
        Assert.Empty(await repository.GetBomAsync(projectId, BomKind.NonStandard, default));
        Assert.Equal(draft.Id, Assert.Single(await repository.ListBomVersionsAsync(projectId, manual.Kind, default)).Id);
        // 旧工作器即使迟到，也不能清除新诊断。
        await repository.FinishArchiveBomFollowupsAsync([claimed], null, default);
        for (var i = 0; i < 12; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(6));
            Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(1, default));
        }
        await CompleteNextAsync(await ArchiveAsync("UNRELATED"));
        var settings = await repository.GetSystemSettingsAsync(default);
        await repository.UpdateSystemSettingsAsync(settings with {
            BomUnitProperty = "核实单位",
            BomPropertyMappings = BomPropertyMappingCatalog.Normalize(settings)
                .Select(item => item.PdmPropertyKey == "unit" ? item with { SolidWorksProperty = "核实单位" } : item).ToArray()
        }, default);
        var pending = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        Assert.True(pending.HandoffsComplete);
        Assert.Equal(wait, pending.UnitWait);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            repository.FinishArchiveBomFollowupsAsync([pending], null, new CancellationToken(true)));
        Assert.Equal(wait, await repository.FindArchiveBomUnitWaitAsync(projectId, default));
        await workflow.CompleteArchiveBatchFollowupsAsync([pending], default);
        var complete = (await repository.FindArchiveBatchAsync(receipt.BatchId, default))!;
        Assert.False(complete.FollowupPending);
        Assert.Null(complete.BomUpdateError);
        Assert.Null(await repository.FindArchiveBomUnitWaitAsync(projectId, default));
        Assert.Equal("010", Assert.Single(await repository.GetBomAsync(projectId, BomKind.NonStandard, default)).Unit);
        var version = Assert.Single(await repository.ListDocumentVersionsAsync(part.Document.Id, default));
        Assert.Equal(part.Version.Id, version.Id);
        Assert.Equal("10", version.PropertySnapshot["单位"]);
    }

    [Fact]
    public async Task CorrectedPartRevisionWakesTheEarlierReceiptWithoutChangingTheAssemblyOrItsOriginalReferences()
    {
        var original = await ArchiveAsync("UNIT-REVISION", "10");
        var first = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        await workflow.CompleteArchiveBatchFollowupAsync(first, default);
        Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(1, default));
        var project = (await repository.FindProjectAsync(original.ProjectId, default))!;
        var root = original.Results.Single(result => result.Document.Kind == DocumentKind.Assembly);
        var source = original.Results.Single(result => result.Document.Kind == DocumentKind.Part);
        var session = Guid.NewGuid();
        clock.Advance(TimeSpan.FromMinutes(1));
        var part = await repository.CheckoutAsync(source.Document.Id, "admin", session, "QA", clock.GetUtcNow().AddMinutes(15), null, default);
        var corrected = Commit(project, part, Node(part), 'D') with
        {
            ExpectedVersionId = source.Version!.Id,
            Properties = new Dictionary<string, string?>(source.Version.PropertySnapshot) { ["单位"] = "台" }
        };
        var newer = await repository.CheckInBatchVersionsAsync(Guid.NewGuid(), "unit-corrected", "admin", session,
            [new(part.Id, corrected)], default);
        var group = await repository.ListArchiveBatchFollowupsAsync(10, default);
        Assert.Equal(2, group.Count);
        Assert.Contains(group, item => item.Receipt.BatchId == original.BatchId && item.UnitWait is not null);
        Assert.Contains(group, item => item.Receipt.BatchId == newer.BatchId && item.UnitWait is null);
        await workflow.CompleteArchiveBatchFollowupsAsync(group, default);
        foreach (var id in new[] { original.BatchId, newer.BatchId })
        {
            var receipt = (await repository.FindArchiveBatchAsync(id, default))!;
            Assert.False(receipt.FollowupPending);
            Assert.Null(receipt.BomUpdateError);
        }
        Assert.Null(await repository.FindArchiveBomUnitWaitAsync(project.Id, default));
        Assert.Equal("002", Assert.Single((await repository.ReadArchiveBomSourceAsync(project.Id, default)).Items,
            item => item.SourceDocumentId == part.Id).Unit);
        var unchanged = Assert.Single(await repository.ListDocumentVersionsAsync(root.Document.Id, default));
        Assert.Equal(root.Version!.Id, unchanged.Id);
        Assert.Equal(source.Version.Revision, Assert.Single(unchanged.ReferenceSnapshot.Children).Revision);
        var versions = await repository.ListDocumentVersionsAsync(part.Id, default);
        Assert.Equal(2, versions.Count);
        Assert.Equal("10", versions.Single(version => version.Id == source.Version.Id).PropertySnapshot["单位"]);
        Assert.Equal("台", versions.Single(version => version.Id != source.Version.Id).PropertySnapshot["单位"]);
    }

    private async Task<ApprovalTask> LockAsync(Guid projectId, ReleaseScope scope, BomItem? selected = null)
    {
        var packageId = Guid.NewGuid();
        var task = new ApprovalTask(Guid.NewGuid(), packageId, ApprovalStage.Approval, "admin", null, null, null, null);
        await repository.CreateReleasePackageAsync(new(packageId, projectId, "RP-" + scope,
            ReleasePackageState.Approval, null, "M1", "E1", [task], clock.GetUtcNow(), null, null)
            {
                Scope = scope,
                SelectedBomItemIds = selected is null ? [] : [selected.Id],
                NonStandardBomSnapshot = selected is null ? [] : [selected]
            }, default);
        return task;
    }

    private async Task RejectAsync(ApprovalTask task)
    {
        var result = await repository.DecideApprovalAsync(task.Id, task.Assignee, ApprovalDecision.Rejected,
            "退回设计修改", false, null, default);
        Assert.Equal(ReleasePackageState.Rejected, result.State);
    }

    private async Task CompleteNextAsync(ArchiveBatchReceipt expected)
    {
        var work = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        Assert.Equal(expected.BatchId, work.Receipt.BatchId);
        Assert.Null(await workflow.CompleteArchiveBatchFollowupsAsync([work], default));
        var receipt = await repository.FindArchiveBatchAsync(expected.BatchId, default);
        Assert.NotNull(receipt);
        Assert.False(receipt.FollowupPending);
        var row = Assert.Single(await repository.GetBomAsync(expected.ProjectId, BomKind.NonStandard, default));
        Assert.Equal(expected.Results.Single(result => result.Document.Kind == DocumentKind.Part).Document.Id, row.SourceDocumentId);
        Assert.Equal(3, row.Quantity);
        foreach (var result in expected.Results)
        {
            var version = Assert.Single(await repository.ListDocumentVersionsAsync(result.Document.Id, default));
            Assert.Equal(result.Version!.Id, version.Id);
            Assert.Equal(result.Version.Sha256, version.Sha256);
        }
    }

    public class BeforeApply : DispatchProxy
    {
        public IPdmRepository Target = null!;
        public Func<Task> Change = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IPdmRepository.ApplyBomBatchAsync)
                ? ApplyAsync(method, args)
                : method.Invoke(Target, args);

        private async Task ApplyAsync(MethodInfo method, object?[]? args)
        {
            await Change();
            await (Task)method.Invoke(Target, args)!;
        }
    }

    private PdmWorkflowService WithConcurrentChange(Func<Task> change)
    {
        var proxy = DispatchProxy.Create<IPdmRepository, BeforeApply>();
        var hook = (BeforeApply)proxy;
        hook.Target = repository;
        hook.Change = change;
        return new PdmWorkflowService(proxy, null!, null!, clock);
    }

    [Fact]
    public async Task ApprovalStartingDuringGenerationPreventsWritingRowsAndDrafts()
    {
        var receipt = await ArchiveAsync("WRITE-LOCK");
        var claimed = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        ApprovalTask? task = null;
        var concurrent = WithConcurrentChange(async () =>
        {
            task = await LockAsync(receipt.ProjectId, ReleaseScope.NonStandardWithDrawing);
        });
        var active = await concurrent.CompleteArchiveBatchFollowupsAsync([claimed], default);
        Assert.Equal(ReleaseScope.NonStandardWithDrawing, active?.Scope);
        Assert.True((await repository.FindArchiveBatchAsync(receipt.BatchId, default))!.FollowupPending);
        Assert.Empty(await repository.GetBomAsync(receipt.ProjectId, BomKind.NonStandard, default));
        Assert.Empty(await repository.ListBomVersionsAsync(receipt.ProjectId, null, default));
        await RejectAsync(task!);
        clock.Advance(TimeSpan.FromMinutes(6));
        await CompleteNextAsync(receipt);
    }

    [Theory]
    [InlineData(BomKind.NonStandard)]
    [InlineData(BomKind.Electrical)]
    public async Task ConcurrentManualEditIsNeverOverwrittenAndOnlyMechanicalChangesRequireRetry(BomKind kind)
    {
        var receipt = await ArchiveAsync("WRITE-EDIT");
        var claimed = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        var manual = new BomItem(Guid.NewGuid(), receipt.ProjectId, kind, 1, "MANUAL", "手工维护物料",
            4, "001", null, null, "A", false) { Source = "Manual", IsManuallyOverridden = true };
        var concurrent = WithConcurrentChange(() => repository.ReplaceBomAsync(receipt.ProjectId, kind, [manual], default));
        if (kind == BomKind.NonStandard)
        {
            await Assert.ThrowsAsync<PdmConflictException>(() => concurrent.CompleteArchiveBatchFollowupsAsync([claimed], default));
            Assert.True((await repository.FindArchiveBatchAsync(receipt.BatchId, default))!.FollowupPending);
            Assert.Empty(await repository.ListBomVersionsAsync(receipt.ProjectId, null, default));
        }
        else
        {
            Assert.Null(await concurrent.CompleteArchiveBatchFollowupsAsync([claimed], default));
            Assert.False((await repository.FindArchiveBatchAsync(receipt.BatchId, default))!.FollowupPending);
            Assert.Single(await repository.GetBomAsync(receipt.ProjectId, BomKind.NonStandard, default));
            Assert.Single(await repository.ListBomVersionsAsync(receipt.ProjectId, BomKind.NonStandard, default));
            Assert.Empty(await repository.ListBomVersionsAsync(receipt.ProjectId, BomKind.Electrical, default));
        }
        var saved = Assert.Single(await repository.GetBomAsync(receipt.ProjectId, kind, default));
        Assert.Equal(manual.Id, saved.Id);
        Assert.Equal(4, saved.Quantity);
        Assert.True(saved.IsManuallyOverridden);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyChangedReviewInstancesWaitAndResumeAfterRejection(bool manual)
    {
        var receipt = await ArchiveAsync("SPLIT", secondPart: true);
        var project = receipt.ProjectId;
        var initial = await workflow.GenerateMechanicalBomAsync(project, true, "admin", UserRole.Administrator, default);
        var held = Assert.Single(initial.NonStandardItems, row => row.Quantity == 3) with { Quantity = 1 };
        var other = Assert.Single(initial.NonStandardItems, row => row.Quantity == 4) with { Quantity = 2 };
        await repository.ReplaceBomAsync(project, BomKind.NonStandard, [held, other], default);
        var task = await LockAsync(project, ReleaseScope.NonStandardLongLead, held);
        var batch = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        if (manual)
        {
            await repository.FinishArchiveBomFollowupsAsync([batch], null, default);
            var preview = await workflow.GenerateMechanicalBomAsync(project, false, "admin", UserRole.Administrator, default);
            Assert.Contains("预览", preview.DeferredMessage);
            Assert.Null(await repository.FindArchiveBomWarningAsync(project, default));
            var saved = await workflow.GenerateMechanicalBomAsync(project, true, "admin", UserRole.Administrator, default);
            Assert.Contains("自动重新对账", saved.DeferredMessage);
        }
        else
        {
            var delayed = await workflow.CompleteArchiveBatchFollowupsAsync([batch], default);
            Assert.Equal(task.ReleasePackageId, delayed?.PackageId);
        }
        var rows = await repository.GetBomAsync(project, BomKind.NonStandard, default);
        Assert.Equal(1, Assert.Single(rows, row => row.Id == held.Id).Quantity);
        Assert.Equal(4, Assert.Single(rows, row => row.Id == other.Id).Quantity);
        Assert.Contains(held.DrawingNumber, await repository.FindArchiveBomWarningAsync(project, default));
        Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(1, default));
        await RejectAsync(task);
        var ready = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        Assert.Equal(manual, ready.ReconciliationOnly);
        Assert.Null(await workflow.CompleteArchiveBatchFollowupsAsync([ready], default));
        Assert.Null(await repository.FindArchiveBomWarningAsync(project, default));
        Assert.False((await repository.FindArchiveBatchAsync(receipt.BatchId, default))!.FollowupPending);
        var after = await repository.GetBomAsync(project, BomKind.NonStandard, default);
        Assert.Equal(3, Assert.Single(after, row => row.Id == held.Id).Quantity);
        Assert.Equal(4, Assert.Single(after, row => row.Id == other.Id).Quantity);
        Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(1, default));
    }

    [Fact]
    public async Task ReleasingOneReviewWakesOnlyItsRowsAndKeepsTheOtherPending()
    {
        var receipt = await ArchiveAsync("MULTIPLE", secondPart: true);
        var id = receipt.ProjectId;
        var initial = await workflow.GenerateMechanicalBomAsync(id, true, "admin", UserRole.Administrator, default);
        var first = Assert.Single(initial.NonStandardItems, row => row.Quantity == 3) with { Quantity = 1 };
        var second = Assert.Single(initial.NonStandardItems, row => row.Quantity == 4) with { Quantity = 2 };
        await repository.ReplaceBomAsync(id, BomKind.NonStandard, [first, second], default);
        var a = await LockAsync(id, ReleaseScope.NonStandardLongLead, first);
        var b = await LockAsync(id, ReleaseScope.NonStandardSupplement, second);
        async Task<BomReleaseLock?> CompleteAsync()
        {
            var current = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
            return await workflow.CompleteArchiveBatchFollowupsAsync([current], default);
        }
        Assert.NotNull(await CompleteAsync());
        Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(1, default));
        await RejectAsync(a);
        Assert.Equal(b.ReleasePackageId, (await CompleteAsync())!.PackageId);
        var intermediate = await repository.GetBomAsync(id, BomKind.NonStandard, default);
        Assert.Equal(3, Assert.Single(intermediate, row => row.Id == first.Id).Quantity);
        Assert.Equal(2, Assert.Single(intermediate, row => row.Id == second.Id).Quantity);
        Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(1, default));
        await RejectAsync(b);
        Assert.Null(await CompleteAsync());
        Assert.Null(await repository.FindArchiveBomWarningAsync(id, default));
        Assert.Equal(7, (await repository.GetBomAsync(id, BomKind.NonStandard, default)).Sum(row => row.Quantity));
    }

    [Fact]
    public async Task LockedProjectDoesNotConsumeTheQueueLimitAndResumesImmediatelyAfterRejection()
    {
        var first = await ArchiveAsync("LOCKED");
        var task = await LockAsync(first.ProjectId, ReleaseScope.NonStandardWithDrawing);
        var active = Assert.Single(await ((IPdmRepository)repository).ListActiveBomLocksAsync(first.ProjectId, default));
        Assert.True(PdmWorkflowService.BlocksMechanicalBom(active));
        var pending = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        Assert.NotNull(await workflow.CompleteArchiveBatchFollowupsAsync([pending], default));
        var queued = await repository.FindArchiveBatchAsync(first.BatchId, default);
        Assert.Contains("自动重新对账", queued!.BomUpdateError);
        Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(1, default));
        clock.Advance(TimeSpan.FromSeconds(1));
        var next = await ArchiveAsync("FREE");
        await CompleteNextAsync(next);
        Assert.True((await repository.FindArchiveBatchAsync(first.BatchId, default))!.FollowupPending);
        Assert.Empty(await repository.GetBomAsync(first.ProjectId, BomKind.NonStandard, default));
        await RejectAsync(task);
        await CompleteNextAsync(first);
        Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(20, default));
    }

    [Fact]
    public async Task ApprovalStartingAfterClaimDefersOnlyBomUntilTheNextEligibleAttempt()
    {
        var receipt = await ArchiveAsync("RACE");
        var claimed = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        var task = await LockAsync(receipt.ProjectId, ReleaseScope.NonStandardWithDrawing);
        var blocked = await workflow.CompleteArchiveBatchFollowupsAsync([claimed], default);
        Assert.NotNull(blocked);
        Assert.Equal(receipt.ProjectId, blocked.ProjectId);
        Assert.True((await repository.FindArchiveBatchAsync(receipt.BatchId, default))!.FollowupPending);
        Assert.Empty(await repository.GetBomAsync(receipt.ProjectId, BomKind.NonStandard, default));
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(1, default));
        await RejectAsync(task);
        await CompleteNextAsync(receipt);
    }

    [Theory]
    [InlineData(ReleaseScope.ElectricalFormal)]
    [InlineData(ReleaseScope.ElectricalSupplement)]
    [InlineData(ReleaseScope.ElectricalLongLead)]
    [InlineData(ReleaseScope.StandardLongLead)]
    [InlineData(ReleaseScope.StandardFormal)]
    public async Task OtherDisciplineApprovalsDoNotDelayNonStandardBom(ReleaseScope scope)
    {
        var receipt = await ArchiveAsync("INDEPENDENT");
        var task = await LockAsync(receipt.ProjectId, scope);
        var active = Assert.Single(await ((IPdmRepository)repository).ListActiveBomLocksAsync(receipt.ProjectId, default));
        Assert.False(active.Covers(BomKind.NonStandard));
        await CompleteNextAsync(receipt);
        Assert.Equal(ReleasePackageState.Approval, (await repository.FindReleasePackageAsync(task.ReleasePackageId, default))!.State);
    }
}
