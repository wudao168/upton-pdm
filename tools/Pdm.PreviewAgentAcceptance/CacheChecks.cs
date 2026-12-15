using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Upton.Pdm.PreviewAgent;
using AgentProgram = Upton.Pdm.PreviewAgent.Program;

internal static partial class Program
{
    private static void CacheChecks(string id)
    {
        var root = Directory.CreateDirectory(Path.Combine(directory, "cache-checks")).FullName;
        var profile = new AgentOptions {
            WorkRoot=Directory.CreateDirectory(Path.Combine(root,"work")).FullName,
            DataDirectory=Path.Combine(root,"state"), ServerUrl="http://127.0.0.1:5080", Token="test"
        };
        var install = Directory.CreateDirectory(Path.Combine(root,"install")).FullName;
        var journal = new AgentJournal(Path.Combine(root,"journal"),30);
        var now = DateTime.UtcNow;
        CacheReport Run(bool clean, long space=50000) =>
            new AgentCache(profile,id,install,clean,now,null).Run(journal,space);
        string FileAt(string parent, string name, string data, int hours)
        {
            var path = Path.Combine(parent,name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path,data);
            File.SetLastWriteTimeUtc(path,now.AddHours(-hours));
            return path;
        }
        string Job(int hours, bool failed = false, string owner = null)
        {
            var name = Guid.NewGuid().ToString("N");
            var path = Path.Combine(profile.WorkRoot,name);
            FileAt(path,AgentCache.JobMarker,(owner ?? id)+"/"+name,hours);
            FileAt(path,"request.zip","interrupted",hours);
            if (failed) FileAt(path,"worker-result.json","{}",hours);
            Directory.SetLastWriteTimeUtc(path,now.AddHours(-hours));
            return path;
        }
        string Receipt(int minutes, bool valid = true)
        {
            var dispatch = Guid.NewGuid();
            var path = Path.Combine(root,"sample.zip");
            using (var zip = ZipFile.Open(path,ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("result.json").Open()))
                writer.Write(Json.Serialize(new { DispatchId=valid ? dispatch.ToString("N") : "wrong" }));
            var retained = AgentProgram.RetainResult(profile,dispatch,path);
            File.SetLastWriteTimeUtc(retained,now.AddMinutes(-minutes));
            return retained;
        }
        string Backup(int n, bool success)
        {
            var dir = Path.Combine(install,"backup-2026110"+n+"-000000");
            // 仅写入格式占位字符串，禁止运行测试文件。
            FileAt(dir,"PdmPreviewAgent.json","{}",240);
            FileAt(dir,"Upton.Pdm.PreviewAgent.exe","fixture",240);
            FileAt(dir,"preview-worker/Upton.Pdm.SolidWorks.PreviewWorker.exe","fixture",240);
            if (success) FileAt(dir,"upgrade-result.json",Json.Serialize(new {
                Result="升级成功", Backup=dir, ConfigurationPreserved=true, Version="1.3."+n+".0" }),240);
            return dir;
        }
        string OldJob(bool extra)
        {
            var dir = Path.Combine(profile.WorkRoot,Guid.NewGuid().ToString("N"));
            var source = FileAt(dir,"sources/样本.SLDPRT","test",240);
            var output = FileAt(dir,"outputs/样本.pdf","test",240);
            if (extra) FileAt(dir,"sources/其他图档.SLDPRT","keep",240);
            FileAt(dir,"worker-manifest.json",Json.Serialize(new { Jobs = new[] { new {
                DocumentId=Guid.NewGuid(), SourcePath=source, OutputPath=output } } }),240);
            foreach (var child in Directory.GetDirectories(dir)) Directory.SetLastWriteTimeUtc(child,now.AddHours(-240));
            Directory.SetLastWriteTimeUtc(dir,now.AddHours(-240));
            return dir;
        }
        var oldVerified = OldJob(false);
        var mixed = OldJob(true);
        var early = Job(23);
        var old = Job(25);
        var active = AgentProgram.ActiveJob = Job(50);
        var locked = Job(50);
        var foreign = Job(50,false,Guid.NewGuid().ToString("N"));
        var unknown = Job(55);
        FileAt(unknown,"用户原件.txt","keep",55);
        Directory.SetLastWriteTimeUtc(unknown,now.AddHours(-55));
        var recentDiagnostic = Job(72,true);
        var expiredDiagnostic = Job(192,true);
        var fresh = Receipt(59);
        var stale = Receipt(61);
        var mismatch = Receipt(99,false);
        var valid1 = Backup(1,true);
        var valid2 = Backup(2,true);
        var valid3 = Backup(3,true);
        var unverified = Backup(4,false);
        var updates = Path.Combine(install,".preview-updates");
        var digest = new string('a',64);
        var package = FileAt(updates,digest+".zip","test",48);
        var attempted = FileAt(updates,digest+".zip.attempted","1.4.0.0",48);
        var partial = FileAt(updates,new string('b',64)+".zip.part","test",5);
        var stage = Path.Combine(updates,Guid.NewGuid().ToString("N"));
        FileAt(stage,".uplm-stage",id+"/"+Path.GetFileName(stage),72);
        FileAt(stage,"Update.ps1","# fixture",72);
        Directory.SetLastWriteTimeUtc(stage,now.AddHours(-72));
        var batch = journal.Begin("test");
        journal.Update(batch.Id,b=>b.ReceivedUtc=now.AddDays(-40));
        journal.Complete(batch.Id,true);
        var view = Run(false);
        Check(view.Eligible > 0 && view.Total > view.Eligible && File.Exists(stale) && Directory.Exists(old) &&
            journal.Snapshot().Count==1, "容量预览只读且区分受保护文件");
        CacheReport removed;
        using (File.Open(Path.Combine(locked,"request.zip"),FileMode.Open,FileAccess.Read,FileShare.None))
            removed=Run(true,100);
        Check(removed.Pressure && removed.Released > 0 && removed.Total+removed.Released==view.Total &&
            Directory.Exists(early) && !Directory.Exists(old) && Directory.Exists(active) &&
            File.Exists(Path.Combine(locked,AgentCache.JobMarker)), "低空间只清过期残留，跳过活动和锁定文件，字节守恒");
        Check(!Directory.Exists(oldVerified) && File.Exists(Path.Combine(mixed,"sources","其他图档.SLDPRT")) &&
            File.Exists(Path.Combine(mixed,"sources","样本.SLDPRT")), "可核实旧批次清理，混入清单外图档时保留整组");
        Check(Directory.Exists(foreign) && File.Exists(Path.Combine(unknown,"用户原件.txt")) &&
            File.Exists(mismatch), "不同主机、未知文件和回执身份不符时保留");
        Check(File.Exists(fresh) && !File.Exists(stale) && journal.Snapshot().Count==0 &&
            !Directory.Exists(expiredDiagnostic) && File.Exists(Path.Combine(recentDiagnostic,"worker-result.json")) &&
            !File.Exists(Path.Combine(recentDiagnostic,"request.zip")), "回传、失败诊断、历史及模型分期限清理");
        using (var response = new MemoryStream())
            Check(AgentProgram.ReplayAsync(response,profile,Guid.Parse(Path.GetFileNameWithoutExtension(fresh))).GetAwaiter().GetResult(),
                "低磁盘清理后仍可取回有效回执");
        Check(!Directory.Exists(valid1) && Directory.Exists(valid2) && Directory.Exists(valid3) &&
            Directory.Exists(unverified) && !File.Exists(package) && File.Exists(attempted) &&
            File.Exists(partial) && !Directory.Exists(stage), "保留两份已验证备份、失败备份、更新防重标记和新下载");
        AgentProgram.ActiveJob = null;
        Check(Run(true).Released > 0 && !Directory.Exists(active) && !Directory.Exists(locked) && Run(true).Released==0,
            "任务结束和锁解除后补清，重复执行结果一致");
        Check(!AgentProgram.CleanupDue(profile,now.AddMinutes(1),now.AddSeconds(1),now,100) &&
            AgentProgram.CleanupDue(profile,now.AddMinutes(5),now,now,9000) &&
            AgentProgram.CleanupDue(profile,now,now,now,40000), "低空间提前清理及频率限制");
        AgentProgram.LastCache = new CacheReport();
        AgentProgram.LastCache.Count(CacheKind.Receipts, 20L*1073741824L, false);
        Check(AgentProgram.CleanupDue(profile,now.AddMinutes(9),now,now,40000), "达到 20 GB 软上限提前执行维护");
        AgentProgram.LastCache = null;
        profile.CustomCachePolicy=true;
        profile.CleanupMinutes=13;
        profile.ResultRetentionMinutes=95;
        profile.BackupCount=4;
        profile.CacheLimitGb=33;
        profile.Save();
        var loaded=AgentOptions.Load(new[]{"--dataroot",profile.DataDirectory});
        Check(loaded.CleanupMinutes==13 && loaded.ResultRetentionMinutes==95 && loaded.BackupCount==4 && loaded.CacheLimitGb==33,
            "自定义清理规则重启保留");

        var buffer = new byte[128*1024];
        for (int i=0; i<128; ++i)
        {
            var path = Job(30);
            var req = Path.Combine(path,"request.zip");
            File.WriteAllBytes(req, buffer);
            File.SetLastWriteTimeUtc(req,now.AddHours(-30));
            Directory.SetLastWriteTimeUtc(path,now.AddHours(-30));
        }
        var sw=Stopwatch.StartNew();
        var baseline=Directory.GetFiles(Path.Combine(profile.WorkRoot,"receipts"),"*.zip")
            .Select(path=>new FileInfo(path)).OrderBy(f=>f.LastWriteTimeUtc).ToArray();
        journal.Prune(30);
        double original=sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        var estimate=Run(false);
        double measured=sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        var result=Run(true);
        double actual=sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        var idle=Run(true);
        Console.WriteLine($"cache 128x128KiB, receipts={baseline.Length}, oldScan={original:F1}ms, view={measured:F1}ms, cleanup={actual:F1}ms, idle={sw.Elapsed.TotalMilliseconds:F1}ms, bytes={result.Released}");
        Check(result.Released==estimate.Eligible && result.Released>16777216 && idle.Released==0,
            "批量清理与扫描预估一致");
    }
}
