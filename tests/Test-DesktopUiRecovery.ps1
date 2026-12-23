#requires -Version 7.4
# 用虚拟时钟回放服务冷启动，不访问实际服务器，不启动桌面程序。
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '../src/Pdm.Desktop'
$source = Get-Content (Join-Path $root 'ServerUiRecovery.cs') -Raw
Add-Type -TypeDefinition ($source + @"
public static class DesktopRecoveryTests
{
    private static void Check(bool value)
    {
        if (!value) throw new InvalidOperationException("客户端界面恢复断言失败");
    }

    public static async Task<int> Replay(int readyMs, int initialFailures)
    {
        var elapsed = 0;
        var navigations = 0;
        var errors = initialFailures;
        await ServerUiRecovery.ConnectAsync( initialFailures, CancellationToken.None,
            token => elapsed < readyMs
                ? Task.FromException<string>(new TaskCanceledException())
                : Task.FromResult("new version"),
            version => {
                Check(ServerUiRecovery.Address("https://server/", version) == "https://server/?configuration=new%20version");
                navigations++;
            },
            (count, error) => Check(count == ++errors),
            (delay, token) => {
                Check(delay.TotalSeconds > 0 && delay.TotalSeconds <= 30);
                elapsed += (int)delay.TotalMilliseconds;
                return Task.CompletedTask;
            });
        Check(navigations == 1 && elapsed >= readyMs && elapsed - readyMs <= 30000);
        return elapsed;
    }

    public static async Task Cancel(bool duringRequest)
    {
        using var cancel = new CancellationTokenSource();
        bool navigated = false;
        try
        {
            await ServerUiRecovery.ConnectAsync(duringRequest ? 0 : 1, cancel.Token,
                token => { cancel.Cancel(); return Task.FromResult("old"); },
                version => navigated = true, (n, e) => Check(false),
                (delay, token) => { cancel.Cancel(); return Task.CompletedTask; });
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested && !navigated) { return; }
        Check(false);
    }

    public static void Status()
    {
        Check(!ServerUiRecovery.Succeeded(false, 200) && !ServerUiRecovery.Succeeded(true, 503));
        Check(!ServerUiRecovery.Succeeded(true, 404) && !ServerUiRecovery.Succeeded(true, 204));
        Check(ServerUiRecovery.Succeeded(true, 200) && ServerUiRecovery.Succeeded(true, 304));
        Check(ServerUiRecovery.Address("http://server/", "42", "review-overlay.html") == "http://server/review-overlay.html?configuration=42");
    }
}
"@)
[Upton.Pdm.Desktop.DesktopRecoveryTests]::Status()
foreach ($duringRequest in $true,$false) {
    [Upton.Pdm.Desktop.DesktopRecoveryTests]::Cancel($duringRequest).GetAwaiter().GetResult() | Out-Null
}
foreach ($ready in 0,29098,25604,27377,600000) {
    $elapsed = [Upton.Pdm.Desktop.DesktopRecoveryTests]::Replay($ready,0).GetAwaiter().GetResult()
    if ($ready -le 30000 -and ($elapsed - $ready) -gt 5000) { throw '未按预期恢复' }
    "模拟服务就绪 $ready ms，发起导航 $elapsed ms"
}
if ([Upton.Pdm.Desktop.DesktopRecoveryTests]::Replay(0,1).GetAwaiter().GetResult() -ne 2000) { throw '导航重试间隔异常' }

# 回放客户端实际轮询方法，使用虚拟时间和模拟服务器。当前连接由主窗口持有。
$windowSource = Get-Content (Join-Path $root 'MainWindow.xaml.cs') -Raw
$monitor = [regex]::Match($windowSource, '(?ms)^    private async Task MonitorBootstrapAsync\(\)\s*\{.*?^    \}').Value
if (!$monitor.Contains('Task.Delay(')) { throw '未找到客户端后台轮询入口' }
$monitor = $monitor.Replace('Task.Delay(', 'WaitAsync(')
Add-Type -TypeDefinition (@"
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public sealed class DesktopBootstrapPollingTests
{
    private sealed record Configuration(string Version, string UiBaseUrl, string ApiBaseUrl, int PollSeconds);

    private sealed class BootstrapLoader
    {
        private string address = "https://original/";
        private int reads;
        public string GetServerAddress() => address;

        public Task<Configuration> LoadAsync(CancellationToken token, bool allowCache)
        {
            token.ThrowIfCancellationRequested();
            if (allowCache) throw new InvalidOperationException("轮询应读取在线配置");
            if (++reads == 2) throw new InvalidOperationException("模拟网络故障");
            if (reads == 3) address = "https://changed/";
            return Task.FromResult(new Configuration("v" + reads, "https://new-ui/", "https://new-api/", reads + 6));
        }
    }

    private readonly CancellationTokenSource bootstrapLifetime = new();
    private readonly BootstrapLoader ClientBootstrapLoader = new();
    private readonly List<int> pollIntervals = new();
    private readonly List<string> queuedVersions = new();
    private readonly bool workspaceNavigationReady = true;
    private readonly bool showingServerSettings = false;
    private Configuration bootstrapConfiguration = new("old", "https://original-ui/", "https://original-api/", 30);
    private Configuration? updateConfiguration;
    private int failures;

    private Task WaitAsync(TimeSpan interval, CancellationToken token)
    {
        pollIntervals.Add((int)interval.TotalSeconds);
        if (pollIntervals.Count <= 4) return Task.CompletedTask;
        bootstrapLifetime.Cancel();
        return Task.FromCanceled(token);
    }

    private void QueueClientUpdates(Configuration latest, bool automatic)
    {
        if (!automatic) throw new InvalidOperationException("轮询应使用后台更新模式");
        queuedVersions.Add(latest.Version);
        if (latest.Version == "v1") throw new InvalidOperationException("模拟更新包下载失败");
    }

    private void AppendClientDiagnostic(string message) => failures++;

$monitor

    public static async Task VerifyAsync()
    {
        var window = new DesktopBootstrapPollingTests();
        var active = window.bootstrapConfiguration;
        await window.MonitorBootstrapAsync();
        if (!ReferenceEquals(active, window.bootstrapConfiguration)
            || window.updateConfiguration?.Version != "v4"
            || !window.queuedVersions.SequenceEqual(new[] { "v1", "v4" })
            || !window.pollIntervals.SequenceEqual(new[] { 30, 7, 7, 7, 10 })
            || window.failures != 1)
            throw new InvalidOperationException("后台更新改变了当前连接、误用了已切换服务器的响应或中断后续轮询");
    }
}
"@)
[DesktopBootstrapPollingTests]::VerifyAsync().GetAwaiter().GetResult() | Out-Null
'后台检查版本、网络或下载失败、读取期间切换服务器：当前会话配置保持一致'
