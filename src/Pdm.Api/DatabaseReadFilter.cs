using System.Diagnostics;
using Microsoft.Extensions.Options;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

// 仅用于已确认没有业务写入且会完整物化结果的查询。重试从当前请求的项目范围及
// 授权检查开始，不重放登录、中间件、提交或已经开始发送的响应。
internal sealed class DatabaseReadFilter(IOptions<PdmDatabaseOptions> options, ILogger<DatabaseReadFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method) || System.Transactions.Transaction.Current is not null)
            return await next(context);

        var ct = http.RequestAborted;
        var start = Stopwatch.GetTimestamp();
        var delay = Math.Clamp(options.Value.ReadRetryDelayMilliseconds, 0, 2000);
        var window = Math.Clamp(options.Value.ReadRetryWindowMilliseconds, 0, 10000);
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await next(context);
            }
            catch (Exception error) when (!http.Response.HasStarted &&
                (MySqlReadResilience.IsConnectionFailure(error) || MySqlReadResilience.IsCommandTimeout(error)))
            {
                ct.ThrowIfCancellationRequested();
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (attempt == 1 && elapsed + delay < window && MySqlReadResilience.IsConnectionFailure(error))
                {
                    logger.LogWarning(error, "读取 {Path} 时数据库连接中断，耗时 {Elapsed:F0}ms，等待 {Delay}ms 后重新查询。请求 {Trace}",
                        http.Request.Path, elapsed, delay, http.TraceIdentifier);
                    await Task.Delay(delay, ct);
                    if (Stopwatch.GetElapsedTime(start).TotalMilliseconds < window) continue;
                }

                logger.LogError(error, "读取 {Path} 暂时失败，共 {Attempts} 次，耗时 {Elapsed:F0}ms。请求 {Trace}",
                    http.Request.Path, attempt, Stopwatch.GetElapsedTime(start).TotalMilliseconds, http.TraceIdentifier);
                const string message = "数据库暂时无法完成查询，请稍后刷新重试。";
                return Results.Problem(title: message, detail: message, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }
    }
}
