using System;
using System.Threading;
using System.Threading.Tasks;

namespace Upton.Pdm.Desktop;

internal static class ServerUiRecovery
{
    // 启动期间快速重试，长时间不可用时限制请求频率。
    private static readonly int[] RetrySeconds = { 2, 3, 5, 5, 5, 5, 5, 10, 15, 30 };

    public static TimeSpan Delay(int failures) =>
        TimeSpan.FromSeconds(RetrySeconds[Math.Min(Math.Max(0, failures - 1), RetrySeconds.Length - 1)]);

    public static async Task ConnectAsync<T>(int failures, CancellationToken token,
        Func<CancellationToken, Task<T>> loadOnline, Action<T> navigate,
        Action<int, Exception> failed, Func<TimeSpan, CancellationToken, Task> wait)
    {
        while (true)
        {
            if (failures > 0) await wait(Delay(failures), token);
            token.ThrowIfCancellationRequested();
            try
            {
                var configuration = await loadOnline(token);
                // 切换到服务器设置时，即使旧请求稍后成功，也不能覆盖设置页。
                token.ThrowIfCancellationRequested();
                navigate(configuration);
                return;
            }
            catch (Exception error)
            {
                token.ThrowIfCancellationRequested();
                failed(++failures, error);
            }
        }
    }

    // 本机设置页由虚拟主机提供，可能没有 HTTP 状态码。
    public static bool Succeeded(bool success, int status) =>
        success && (status == 0 || (status >= 200 && status < 300 && status != 204) || status == 304);

    public static string Address(string uiBaseUrl, string version, string page = "") =>
        new Uri(new Uri(uiBaseUrl), $"{page}?configuration={Uri.EscapeDataString(version ?? string.Empty)}").AbsoluteUri;
}
