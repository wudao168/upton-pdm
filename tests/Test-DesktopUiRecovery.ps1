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
