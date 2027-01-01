using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public enum U9ScheduledSyncKind { Materials, Inventory, Procurement, PurchaseCosts, PurchaseAnalysis }

public sealed class U9ScheduledSyncRuns(IOptions<PdmDatabaseOptions> options, TimeProvider clock,
    ILogger<U9ScheduledSyncRuns> logger, U9SyncWorkerTiming? workerTiming = null)
{
    public const string InterruptedMessage = "上次同步在服务退出或运行中断时未完成，请查看最近一次成功时间。";
    private bool UsesMySql => string.Equals(options.Value.Provider, "MySql", StringComparison.OrdinalIgnoreCase);

    public async Task<bool> WithRunAsync(U9ScheduledSyncKind kind, Func<CancellationToken, Task>? run, CancellationToken ct,
        Guid? analysisCompany = null)
    {
        if (!UsesMySql)
        {
            if (run is not null) await run(ct);
            return true;
        }

        // Named locks are session-scoped. Closing this unpooled connection releases the lock even after an error.
        var settings = new MySqlConnectionStringBuilder(options.Value.ConnectionString) { Pooling = false };
        await using var connection = new MySqlConnection(settings.ConnectionString);
        await connection.OpenAsync(ct);
        var args = new { Name = $"UPLM-U9-sync-{kind}{analysisCompany:N}", At = clock.GetUtcNow().UtcDateTime, Message = InterruptedMessage };
        var locked = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT GET_LOCK(SHA2(CONCAT(DATABASE(), ':', @Name), 256), 0)", args, cancellationToken: ct));
        if (locked != 1) return false;
        if (kind != U9ScheduledSyncKind.PurchaseAnalysis)
            await connection.ExecuteAsync(new CommandDefinition($"""
                UPDATE {Table(kind)} SET status='Interrupted', completed_at=@At, last_error=@Message
                WHERE status='Running' AND completed_at IS NULL AND started_at<@At
                """, args, cancellationToken: ct));
        var job = kind switch
        {
            U9ScheduledSyncKind.Materials => "materials",
            U9ScheduledSyncKind.Inventory => "inventory",
            U9ScheduledSyncKind.Procurement => "procurement",
            U9ScheduledSyncKind.PurchaseCosts => "purchase-cost",
            U9ScheduledSyncKind.PurchaseAnalysis => "purchase-analysis",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE u9_sync_attempt SET status='Interrupted',finished_at=@At,error_text=@Message
            WHERE job=@job AND status='Running' AND started_at<@At
                AND (@AllCompanies OR company_key=@CompanyKey)
            """, new { job, args.At, args.Message, AllCompanies = kind == U9ScheduledSyncKind.PurchaseCosts,
                CompanyKey = analysisCompany?.ToString("N") ?? "" }, cancellationToken: ct));
        if (run is null) return true;

        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitor = MonitorConnectionAsync(connection, kind, active);
        try { await run(active.Token); }
        finally
        {
            await active.CancelAsync();
            await monitor;
        }
        return true;
    }

    public async Task<DateTimeOffset?> LastSuccessAsync(U9ScheduledSyncKind kind, CancellationToken ct)
    {
        if (!UsesMySql) return null;
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        await connection.OpenAsync(ct);
        var finishedAt = await connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition($"""
            SELECT completed_at FROM {Table(kind)}
            WHERE status='Succeeded' AND completed_at IS NOT NULL ORDER BY started_at DESC LIMIT 1
            """, cancellationToken: ct));
        return finishedAt is null ? null : new(DateTime.SpecifyKind(finishedAt.Value, DateTimeKind.Utc));
    }

    private async Task MonitorConnectionAsync(MySqlConnection connection, U9ScheduledSyncKind kind, CancellationTokenSource active)
    {
        try
        {
            using var heartbeat = new PeriodicTimer((workerTiming ?? new()).Heartbeat, clock);
            while (await heartbeat.WaitForNextTickAsync(active.Token))
                if (!await connection.PingAsync(active.Token))
                    throw new InvalidOperationException("同步执行连接已断开。");
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "U9C {SyncKind} 同步执行连接中断，已停止本轮工作。", kind);
            await active.CancelAsync();
        }
    }

    private static string Table(U9ScheduledSyncKind kind) => kind switch
    {
        U9ScheduledSyncKind.Materials => "u9_material_full_sync_run",
        U9ScheduledSyncKind.Inventory => "u9_inventory_sync_run",
        U9ScheduledSyncKind.Procurement => "u9_procurement_sync_run",
        U9ScheduledSyncKind.PurchaseCosts => "purchase_cost_sync_run",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
