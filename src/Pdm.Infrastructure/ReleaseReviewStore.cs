using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using PdfSharp.Pdf.IO;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IReleaseReviewStore
{
    // Cache frozen data only. A countersignature or transfer can change the task without updating the package.
    private static readonly MemoryCache ReviewSnapshots = new(new MemoryCacheOptions { SizeLimit = 64 });
    public async Task<ReleasePackage?> ReadReviewPackageAsync(Guid taskId, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var stamp = await db.QuerySingleOrDefaultAsync<(Guid Id, long Version, string State, string Assignee, string? Participants)>(
            new CommandDefinition("""
                SELECT r.id, r.row_version, r.state, a.assignee, a.participants_json
                FROM approval_task a JOIN release_package r ON r.id=a.release_package_id
                WHERE a.id=@taskId AND a.decision_value IS NULL AND r.state IN ('ProcessReview','Approval')
                AND NOT EXISTS (SELECT 1 FROM approval_task b WHERE b.release_package_id=r.id
                                AND b.decision_value IS NULL AND b.step_order < a.step_order)
                """, new { taskId }, cancellationToken: ct));
        if (stamp.Id == Guid.Empty) return null;
        var key = (db.DataSource, db.Database, taskId, stamp);
        if (ReviewSnapshots.TryGetValue(key, out ReleasePackage? cached)) return cached;
        var package = await FindReleasePackageAsync(db, null, stamp.Id, ct);
        if (package == null || package.RowVersion != stamp.Version) return package;
        return ReviewSnapshots.Set(key, package, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(2)));
    }

    public async Task<ReleaseReviewTiming> ReadReviewTimingAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        const string key = "release_approval_workflows";
        var value = await db.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key=@key", new { key }, cancellationToken: ct));
        return ReadApprovalWorkflows(new Dictionary<string,string> { [key] = value ?? "" }).ReviewTiming;
    }

    public async Task<ReviewLedger> ReadReviewAsync(Guid taskId, string actor, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var value = await db.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT ledger_json FROM release_review_progress WHERE task_id=@taskId AND actor=@actor",
            new { taskId, actor }, cancellationToken: ct));
        return value == null ? new() : JsonSerializer.Deserialize<ReviewLedger>(value, jsonOptions)!;
    }

    public async Task<ReviewProgress> RecordReviewAsync(Guid taskId, string actor,
        Func<ReviewCursor?,ReviewLedger,ReviewUpdate> update, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        // Serialize all advances for this account, including a hand-off to a different task or device.
        const string read = """
            INSERT INTO release_review_clock(actor) VALUES (@actor) ON DUPLICATE KEY UPDATE actor=actor;
            SELECT cursor_json FROM release_review_clock WHERE actor=@actor FOR UPDATE;
            SELECT ledger_json FROM release_review_progress WHERE task_id=@taskId AND actor=@actor FOR UPDATE;
            """;
        ReviewCursor? cursor;
        ReviewLedger ledger;
        using (var rows = await db.QueryMultipleAsync(new CommandDefinition(read, new { taskId, actor }, tx, cancellationToken: ct)))
        {
            var clock = await rows.ReadSingleOrDefaultAsync<string>();
            var data = await rows.ReadSingleOrDefaultAsync<string>();
            cursor = clock == null ? null : JsonSerializer.Deserialize<ReviewCursor>(clock, jsonOptions);
            ledger = data == null ? new() : JsonSerializer.Deserialize<ReviewLedger>(data, jsonOptions)!;
        }
        var next = update(cursor, ledger);
        if (next.Cursor != cursor)
        {
            const string write = "UPDATE release_review_clock SET cursor_json=@clock WHERE actor=@actor;";
            const string advance = """
                INSERT INTO release_review_progress(task_id, actor, ledger_json, updated_at)
                VALUES (@taskId,@actor,@data,UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE ledger_json=@data,updated_at=UTC_TIMESTAMP(6);
                """;
            await db.ExecuteAsync(new CommandDefinition(next.Cursor == null ? write : write + advance, new {
                actor, taskId, clock = next.Cursor == null ? null : JsonSerializer.Serialize(next.Cursor, jsonOptions),
                data = JsonSerializer.Serialize(ledger, jsonOptions)
            }, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
        return next.Result;
    }

    public Task<int> ReadElectricalPageCountAsync(ReleasePackage package, ElectricalDrawingReleaseFile file, CancellationToken ct) =>
        ReleaseReviewPdf.Pages(this, package, file, ct);
}

public sealed partial class InMemoryPdmRepository : IReleaseReviewStore
{
    public Task<ReleasePackage?> ReadReviewPackageAsync(Guid taskId, CancellationToken ct) =>
        FindReleasePackageByApprovalTaskAsync(taskId, ct);
    private readonly Dictionary<string,ReviewCursor?> reviewClocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(Guid,string),ReviewLedger> reviewLedgers = new();

    public async Task<ReleaseReviewTiming> ReadReviewTimingAsync(CancellationToken ct) =>
        (await GetSystemSettingsAsync(ct)).ApprovalWorkflows.ReviewTiming;

    public Task<ReviewProgress> RecordReviewAsync(Guid taskId, string actor,
        Func<ReviewCursor?,ReviewLedger,ReviewUpdate> update, CancellationToken ct)
    {
        lock (gate)
        {
            var id = (taskId, actor.ToUpperInvariant());
            var ledger = CloneLedger(reviewLedgers.GetValueOrDefault(id));
            var next = update(reviewClocks.GetValueOrDefault(actor), ledger);
            reviewClocks[actor] = next.Cursor;
            reviewLedgers[id] = ledger;
            return Task.FromResult(next.Result);
        }
    }

    private static ReviewLedger CloneLedger(ReviewLedger? source) => source == null ? new() : new()
    {
        StartedAt = source.StartedAt,
        ElapsedMs = source.ElapsedMs, Seen = source.Seen, Total = source.Total,
        ViewedPages = source.ViewedPages.ToDictionary(p => p.Key, p => p.Value.ToArray()),
        Times = source.Times.ToDictionary(p => p.Key, p => p.Value.ToArray())
    };

    public Task<ReviewLedger> ReadReviewAsync(Guid taskId, string actor, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(CloneLedger(reviewLedgers.GetValueOrDefault((taskId, actor.ToUpperInvariant()))));
    }

    public Task<int> ReadElectricalPageCountAsync(ReleasePackage package, ElectricalDrawingReleaseFile file, CancellationToken ct) =>
        ReleaseReviewPdf.Pages(this, package, file, ct);
}

internal static class ReleaseReviewPdf
{
    private static readonly MemoryCache Counts = new(new MemoryCacheOptions { SizeLimit = 512 });
    internal static async Task<int> Pages(IPdmRepository repository, ReleasePackage package, ElectricalDrawingReleaseFile file, CancellationToken ct)
    {
        var key = (package.Id, file.VersionId, file.FileLength, file.Sha256);
        if (Counts.TryGetValue(key, out int count)) return count;
        var project = await repository.FindProjectAsync(package.ProjectId, ct) ?? throw new PdmNotFoundException("找不到审批项目。");
        var path = StorageLocationPolicy.ResolveUnder(StorageLocationPolicy.Normalize(project.VaultLocation),
            Path.Combine(".release-staging", package.Number, file.FileName));
        if (!await ReleaseDeliveryFiles.MatchesAsync(path, file.FileLength, file.Sha256, ct))
            throw new PdmConflictException("电气图纸暂存文件与送审版本不一致，请联系发布人。");
        try
        {
            using var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            count = pdf.PageCount;
            if (count <= 0) throw new InvalidDataException();
            return Counts.Set(key, count, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new PdmRuleException("无法核实送审 PDF 的图页数量，请联系发布人核对文件。");
        }
    }
}
