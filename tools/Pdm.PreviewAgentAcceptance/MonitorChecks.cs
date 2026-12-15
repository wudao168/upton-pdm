using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using Upton.Pdm.PreviewAgent;
using Upton.Pdm.Protocol;
using AgentProgram = Upton.Pdm.PreviewAgent.Program;

internal static partial class Program
{
    private static async Task MonitorChecks(HttpClient client, AgentOptions options, string id)
    {
        var basic = Json.Deserialize<Dictionary<string,object>>(await client.GetStringAsync("/health"));
        Check(basic["monitor"] == null, "普通健康检查隐藏主机统计");
        async Task<string> Query(string secret, int offset)
        {
            var nonce = DateTimeOffset.UtcNow.AddMinutes(offset).ToUnixTimeSeconds() + "." + Guid.NewGuid().ToString("N");
            using var req = new HttpRequestMessage(HttpMethod.Get,"/health");
            req.Headers.Add(PlmHttpContract.MonitorNonce,nonce);
            req.Headers.Add(PlmHttpContract.MonitorAuth,PlmHttpContract.MonitorSignature(secret,id,nonce));
            using var response = await client.SendAsync(req);
            var data = Json.Deserialize<Dictionary<string,object>>(await response.Content.ReadAsStringAsync());
            var body = (string)data["monitor"];
            if (body != null) Check((string)data["monitorSignature"] == PlmHttpContract.MonitorSignature(options.Token,id,nonce,body), "统计响应绑定本次请求");
            return body;
        }
        Check(await Query("wrong",0) == null && await Query(options.Token,-2) == null, "拒绝错误或过期监控签名");
        options.WarningFreeSpaceMb = int.MaxValue;
        var metrics = Json.Deserialize<PreviewHostMetrics>(await Query(options.Token,0));
        Check(metrics.DiskLow && !metrics.DiskBlocked && metrics.FreeMb > 0, "低空间预警不干扰接单");
        options.WarningFreeSpaceMb = 5120;
        var clock = typeof(AgentProgram).GetField("workerProgress",PrivateStatic);
        clock.SetValue(null, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 601);
        Check(AgentProgram.LocalMetrics().Stalled, "长时间没有转换进度");
        clock.SetValue(null,0L);
        Check(!AgentProgram.LocalMetrics().Stalled, "空闲无超时提醒");
        var watch = new OfflineWatch();
        var now = DateTime.UtcNow;
        bool Offline(int sec, string state = "离线") => watch.Observe(state, now.AddSeconds(sec), 120);
        Check(!Offline(0) && !Offline(40) && !Offline(80) && Offline(120) && !Offline(125,"空闲") &&
            !Offline(130) && !Offline(260) && !Offline(300, "更新中") && !Offline(340), "连续离线告警，恢复、维护和监控中断重置计时");

        var store = new AgentJournal(Path.Combine(directory,"monitor"),30);
        var sample = (List<AgentBatch>)typeof(AgentJournal).GetField("batches",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(store);
        for (int i=1; i<=1000; i++) sample.Add(new AgentBatch { Number=i,
            ReceivedUtc=now.AddSeconds(-i*2),FinishedUtc=now.AddSeconds(-i),Returned=true,Status="成功",
            Files=Enumerable.Range(1,10).Select(n=>new AgentFileRecord { Status="成功", FileName="图纸"+n }).ToList() });
        var sw = Stopwatch.StartNew();
        var first = store.Statistics(now);
        var initial = sw.Elapsed.TotalMilliseconds;
        Check(first.MeanSeconds==500.5 && first.P95Seconds==950 && first.Succeeded==10000 &&
            first.Batches==1000 && first.Failed==0,"按完成批次计算平均及 P95 耗时");
        List<AgentBatch> snapshot = null;
        long revision = -1;
        store.RefreshSnapshot(ref revision,ref snapshot);
        sw.Restart();
        for(int i=0;i<100;++i) GC.KeepAlive(store.Snapshot());
        var original = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        for(int i=0;i<100;++i)
        {
            if (store.RefreshSnapshot(ref revision,ref snapshot)) throw new InvalidOperationException();
            GC.KeepAlive(store.Statistics(now));
        }
        Console.WriteLine($"1000x10 history, 100 warm refreshes: full={original:F3}ms cached+metrics={sw.Elapsed.TotalMilliseconds:F3}ms firstMetrics={initial:F3}ms");
        Check(store.Statistics(now.AddDays(1)).Batches == 0,"统计窗口滑动剔除旧批次");
        store.Statistics(now);
        var batch = store.Begin("local");
        Check(store.RefreshSnapshot(ref revision,ref snapshot) && snapshot.Count == 1001 && store.Statistics(DateTime.UtcNow).Batches==1000,"接单刷新快照，未结束批次不计入统计");
        store.Update(batch.Id,b=>{ b.StartupIssue=true; b.Files.Add(new AgentFileRecord()); });
        store.Complete(batch.Id,false,"中断");
        var latest = store.Statistics(DateTime.UtcNow);
        Check(latest.Batches==1001 && latest.StartupIssue && latest.NotReturned==1 && latest.Failed==1 &&
            AgentMainForm.Advice(latest,options).Contains("许可"),"中断和启动异常分开统计");
        store.RecordStartupProbe(true);
        Check(!store.Statistics(DateTime.UtcNow).StartupIssue,"自检通过解除启动提醒");
        var doc = store.Begin("local");
        store.Update(doc.Id,b=>b.Files.Add(new AgentFileRecord()));
        store.Complete(doc.Id,true);
        Check(!store.Statistics(DateTime.UtcNow).StartupIssue,"单一图档问题不触发启动提醒");
        store.Complete(store.Begin("local").Id,false);
        Check(AgentMainForm.Advice(store.Statistics(DateTime.UtcNow),options).Contains("连续 3 批"),"连续失败阈值");
        var readers = Enumerable.Range(0,4).Select(_ => Task.Run(() =>
        {
            for (int i=0; i<50; ++i)
            {
                var data = store.Statistics(DateTime.UtcNow);
                if (data.Batches < 1003 || data.Batches > 1004 || data.Succeeded != data.Batches + 8997 ||
                    data.Failed != 2 || data.NotReturned != 2) throw new InvalidOperationException("并发统计不完整");
                data.Batches = -1;
            }
        })).ToArray();
        var ok = store.Begin("local");
        store.Update(ok.Id,b=>b.Files.Add(new AgentFileRecord { Status="成功" }));
        store.Complete(ok.Id,true);
        await Task.WhenAll(readers);
        Check(store.Statistics(DateTime.UtcNow).Batches == 1004, "四路读取期间完成批次，统计一致且副本互相独立");
        var prior = ok.FinishedUtc.Value.AddSeconds(-1);
        Check(store.Statistics(prior).Batches < 1004 && store.Statistics().Batches == 1004,
            "过早采样不得污染已完成批次的实时统计");
        Check(store.Statistics(DateTime.UtcNow).ConsecutiveFailures==0 && store.RefreshSnapshot(ref revision,ref snapshot),
            "成功回传后解除连续失败告警并更新快照");
    }
}
