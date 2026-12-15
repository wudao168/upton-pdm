using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Web.Script.Serialization;

namespace Upton.Pdm.PreviewAgent;

internal enum CacheKind { Temporary, Interrupted, Diagnostics, Receipts, History, Updates, Backups }

internal sealed class CacheReport
{
    private readonly long[] sizes = new long[Enum.GetValues(typeof(CacheKind)).Length];
    public long this[CacheKind kind] => sizes[(int)kind];
    public long Total => sizes.Sum();
    public long Eligible, Released;
    public int Skipped, Removed;
    public bool Pressure;
    public DateTime LastAutomatic;
    public void Count(CacheKind kind, long bytes, bool eligible)
    {
        sizes[(int)kind] += bytes;
        if (eligible) Eligible += bytes;
    }

    public void Deleted(CacheKind kind, long bytes)
    {
        sizes[(int)kind] -= bytes;
        Eligible -= bytes;
        Released += bytes;
        Removed++;
    }

    public static string Size(long bytes) => bytes >= 1073741824 ? (bytes / 1073741824d).ToString("0.00") + " GB" :
        bytes >= 1048576 ? (bytes / 1048576d).ToString("0.0") + " MB" :
        bytes >= 1024 ? (bytes / 1024d).ToString("0.0") + " KB" : bytes + " B";
}

// 仅处理结构及身份可核对的代理文件。先枚举完整候选，执行前再次校验，不递归删除目录。
internal sealed class AgentCache
{
    internal const string JobMarker = ".uplm-job";
    private readonly AgentOptions options;
    private readonly string agent;
    private readonly string install;
    private readonly DateTime now;
    private readonly bool clean;
    private readonly CacheReport report = new CacheReport();
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
    private readonly Action<string> log;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    internal AgentCache(AgentOptions options, string agent, string install, bool clean, DateTime now, Action<string> log)
    {
        this.options = options;
        this.agent = agent;
        this.install = Path.GetFullPath(install);
        this.clean = clean;
        this.now = now;
        this.log = log;
    }

    internal CacheReport Run(AgentJournal journal, long? freeMb)
    {
        Guard(() => Work(new DirectoryInfo(options.WorkRoot)));
        Guard(() => Updates(new DirectoryInfo(install)));
        Guard(() => journal.Prune(options.HistoryRetentionDays, report, clean));
        report.Pressure = report.Total >= options.CacheLimitGb * 1073741824L || freeMb < options.CleanupFreeSpaceMb;
        return report;
    }

    private void Guard(Action work)
    {
        try { work(); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException ||
            ex is ArgumentException || ex is InvalidOperationException || ex is NotSupportedException ||
            ex is FormatException || ex is System.Security.SecurityException)
        {
            report.Skipped++;
            if (clean) log?.Invoke(ex.ToString());
        }
    }

    internal static bool SafeDirectory(DirectoryInfo dir)
    {
        if (dir == null || dir.Parent == null) return false;
        for (; dir != null; dir = dir.Parent)
        {
            dir.Refresh();
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        }
        return true;
    }

    private static bool Plain(FileSystemInfo item) => (item.Attributes & FileAttributes.ReparsePoint) == 0;
    private static bool Id(string name) => Guid.TryParseExact(name, "N", out var id) && id != Guid.Empty;
    private static bool Digest(string name) => name.Length == 64 && name.All(Uri.IsHexDigit);

    private sealed class Item
    {
        public readonly FileInfo File;
        public readonly long Length;
        public readonly DateTime Written;
        public Item(FileInfo file) { File = file; Length = file.Length; Written = file.LastWriteTimeUtc; }
        public bool Unchanged()
        {
            File.Refresh();
            return File.Exists && Plain(File) && File.Length == Length && File.LastWriteTimeUtc == Written;
        }
    }

    private void Process(CacheKind kind, List<Item> items, bool eligible, List<DirectoryInfo> dirs = null)
    {
        var bytes = items.Sum(i => i.Length);
        report.Count(kind, bytes, eligible);
        if (!clean || !eligible) return;
        // 被 CAD、回传或其他程序使用的任一文件都使整组延后。
        foreach (var parent in items.Select(i => i.File.DirectoryName).Distinct(Paths))
            if (!SafeDirectory(new DirectoryInfo(parent))) { report.Skipped++; return; }
        foreach (var item in items)
        {
            if (!item.Unchanged() || item.File.IsReadOnly) { report.Skipped++; return; }
            using var held = item.File.Open(FileMode.Open, FileAccess.Read, FileShare.None);
        }
        foreach (var item in items)
        {
            if (!item.Unchanged() || !SafeDirectory(item.File.Directory)) { report.Skipped++; return; }
            item.File.Delete();
            report.Deleted(kind, item.Length);
        }
        if (dirs != null)
            foreach (var dir in dirs.OrderByDescending(d => d.FullName.Length))
                if (SafeDirectory(dir)) dir.Delete(false);
    }

    private void Work(DirectoryInfo root)
    {
        if (!SafeDirectory(root)) { report.Skipped++; return; }
        foreach (var dir in root.EnumerateDirectories())
        {
            if (!Plain(dir)) { report.Skipped++; continue; }
            if (Paths.Equals(dir.Name, "receipts"))
            {
                Guard(() =>
                {
                    foreach (var zip in dir.EnumerateFiles("*.zip"))
                        if (Plain(zip) && Id(Path.GetFileNameWithoutExtension(zip.Name))) Guard(() => Receipt(zip));
                });
            }
            else if (Id(dir.Name)) Guard(() => Job(dir));
        }
    }

    private void Receipt(FileInfo file)
    {
        var item = new Item(file);
        var expired = item.Written < now.AddMinutes(-Math.Max(1, options.ResultRetentionMinutes));
        if (expired)
        {
            using var archive = ZipFile.OpenRead(file.FullName);
            var entry = archive.GetEntry("result.json");
            if (entry == null || entry.Length > json.MaxJsonLength) { report.Skipped++; return; }
            using var reader = new StreamReader(entry.Open());
            var data = json.Deserialize<Dictionary<string,object>>(reader.ReadToEnd());
            if (data == null || (data.TryGetValue("AgentId", out var host)
                    ? !Paths.Equals(host as string, agent) : file.FullName.StartsWith(@"\\", StringComparison.Ordinal)) ||
                !data.TryGetValue("DispatchId", out var id) ||
                !Paths.Equals(id as string, Path.GetFileNameWithoutExtension(file.Name))) { report.Skipped++; return; }
        }
        Process(CacheKind.Receipts, new List<Item> { item }, expired);
    }

    private sealed class UpgradeResult
    {
        public string Result { get; set; }
        public string Version { get; set; }
        public string Backup { get; set; }
        public bool ConfigurationPreserved { get; set; }
    }

    private static readonly string[] BackupExtras = { "PdmPreviewAgent.json", "agent-settings.json", "agent-task.xml",
        "manager-task.xml", "startup-probe.log", "upgrade-result.json" };

    private void Updates(DirectoryInfo root)
    {
        if (!SafeDirectory(root)) { report.Skipped++; return; }
        var verified = 0;
        foreach (var dir in root.EnumerateDirectories("backup-*").OrderByDescending(d => d.Name, Paths))
        {
            if (!Plain(dir) || !DateTime.TryParseExact(dir.Name, "'backup-'yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)) continue;
            Guard(() =>
            {
                var files = new List<Item>();
                var dirs = new List<DirectoryInfo>();
                if (!Collect(dir, "", files, dirs, n => BackupExtras.Contains(n, Paths) ||
                    Program.Payload.Contains(n, Paths), "preview-worker")) { report.Skipped++; return; }
                var proof = Read<UpgradeResult>(Path.Combine(dir.FullName, "upgrade-result.json"));
                bool Has(string name) => files.Any(f => f.Length > 0 && Paths.Equals(f.File.FullName, Path.GetFullPath(Path.Combine(dir.FullName, name))));
                var valid = proof?.Result == "升级成功" && proof.ConfigurationPreserved &&
                    Version.TryParse(proof.Version, out _) && Paths.Equals(proof.Backup, dir.FullName) &&
                    Has("PdmPreviewAgent.json") && Has("Upton.Pdm.PreviewAgent.exe") && Has("preview-worker/Upton.Pdm.SolidWorks.PreviewWorker.exe");
                if (!valid) report.Skipped++;
                var remove = valid && ++verified > Math.Max(2, options.BackupCount) &&
                    files.All(f => f.Written < now.AddHours(-options.OrphanHours));
                Process(CacheKind.Backups, files.OrderBy(f => f.File.Name == "upgrade-result.json").ToList(), remove, dirs);
            });
        }
        var cache = new DirectoryInfo(Path.Combine(root.FullName, ".preview-updates"));
        if (!cache.Exists || !SafeDirectory(cache)) return;
        foreach (var child in cache.EnumerateFileSystemInfos())
        {
            if (!Plain(child)) { report.Skipped++; continue; }
            if (child is FileInfo package && (package.Name.EndsWith(".zip") || package.Name.EndsWith(".zip.part")) &&
                Digest(package.Name.Split('.')[0]) && (package.Name.Length == 68 || package.Name.Length == 73))
            {
                Guard(() =>
                {
                    var hash = package.Name.Substring(0,64);
                    var marker = new FileInfo(Path.Combine(cache.FullName, hash + ".zip.attempted"));
                    var verifiedPackage = marker.Exists && Plain(marker) && marker.Length <= 64 &&
                        Version.TryParse(File.ReadLines(marker.FullName).FirstOrDefault(), out _);
                    var owner = new FileInfo(Path.Combine(cache.FullName, hash + ".zip.owner"));
                    var known = owner.Exists && Plain(owner) && owner.Length <= 128 && Id(agent) &&
                        File.ReadAllText(owner.FullName) == agent + "/" + hash;
                    var item = new Item(package);
                    var expired = item.Written < now.AddHours(-options.OrphanHours);
                    if (!known && !verifiedPackage && expired) report.Skipped++;
                    var targets = new List<Item> { item };
                    if (known && !File.Exists(Path.Combine(cache.FullName, hash + (package.Name.Length == 68 ? ".zip.part" : ".zip"))))
                        targets.Add(new Item(owner));
                    Process(CacheKind.Updates, targets, expired && (known || verifiedPackage) &&
                        targets.All(t => t.Written < now.AddHours(-options.OrphanHours)));
                });
            }
            if (child is DirectoryInfo stage && Id(stage.Name)) Guard(() =>
            {
                var files = new List<Item>();
                var dirs = new List<DirectoryInfo>();
                if (!Collect(stage, "", files, dirs, n => n == "Update.ps1" || n == "files.json" || n == ".uplm-stage" ||
                    Program.Payload.Any(p => Paths.Equals("payload/" + p, n)), "payload", "payload/preview-worker"))
                { report.Skipped++; return; }
                var owner = new FileInfo(Path.Combine(stage.FullName,".uplm-stage"));
                var known = owner.Exists && Plain(owner) && owner.Length <= 128 && Id(agent) &&
                    File.ReadAllText(owner.FullName) == agent + "/" + stage.Name;
                var legacy = !owner.Exists && files.Any(f => f.File.Name == "Update.ps1") &&
                    files.Any(f => f.File.Name == "files.json") && files.Count == Program.Payload.Length + 2;
                var expired = stage.LastWriteTimeUtc < now.AddHours(-options.OrphanHours) &&
                    files.All(f => f.Written < now.AddHours(-options.OrphanHours));
                if (!known && !legacy) report.Skipped++;
                Process(CacheKind.Updates, files.OrderBy(f => f.File.Name == ".uplm-stage").ToList(),
                    expired && (known || legacy), dirs);
            });
        }
    }

    // 每一级仅准入明确列出的子目录，不遍历未知目录或目录链接。
    private static bool Collect(DirectoryInfo dir, string prefix, List<Item> files, List<DirectoryInfo> dirs,
        Func<string,bool> allowFile, params string[] allowedDirs)
    {
        if (!Plain(dir)) return false;
        dirs.Add(dir);
        foreach (var child in dir.EnumerateFileSystemInfos())
        {
            if (!Plain(child)) return false;
            string relative = prefix + child.Name;
            if (child is DirectoryInfo sub)
            {
                if (!allowedDirs.Contains(relative, Paths) ||
                    !Collect(sub, relative + "/", files, dirs, allowFile, allowedDirs)) return false;
            }
            else if (child is FileInfo file && allowFile(relative)) files.Add(new Item(file));
            else return false;
        }
        return true;
    }

    private T Read<T>(string file) where T : class
    {
        var info = new FileInfo(file);
        return info.Exists && Plain(info) && info.Length <= json.MaxJsonLength ? json.Deserialize<T>(File.ReadAllText(file)) : null;
    }

    private static readonly string[] JobFiles = { JobMarker, "request.zip", "response.zip", "worker-manifest.json", "worker-result.json" };
    private bool HasOnlyJobFiles(DirectoryInfo root, List<Item> residual, Program.WorkerManifest worker)
    {
        var payload = residual.Where(i => !Paths.Equals(i.File.DirectoryName, root.FullName)).ToList();
        if (payload.Count == 0) return true;
        var expected = new HashSet<string>(Paths);
        var archive = residual.FirstOrDefault(i => Paths.Equals(i.File.FullName, Path.Combine(root.FullName, "request.zip")));
        if (archive != null)
        {
            using var zip = ZipFile.OpenRead(archive.File.FullName);
            var entry = zip.GetEntry("manifest.json");
            if (entry == null || entry.Length > json.MaxJsonLength) return false;
            using var reader = new StreamReader(entry.Open());
            var manifest = json.Deserialize<Program.AgentManifest>(reader.ReadToEnd());
            if (manifest?.Jobs == null) return false;
            foreach (var job in manifest.Jobs)
            {
                if (job == null || job.DocumentId == Guid.Empty || string.IsNullOrWhiteSpace(job.FileName) ||
                    string.IsNullOrWhiteSpace(job.OutputName) || Path.GetFileName(job.FileName) != job.FileName ||
                    Path.GetFileName(job.OutputName) != job.OutputName) return false;
                expected.Add(Path.Combine(root.FullName, "sources", job.FileName));
                expected.Add(Path.Combine(root.FullName, "outputs", job.OutputName));
            }
        }
        else
        {
            var manifest = worker ?? Read<Program.WorkerManifest>(Path.Combine(root.FullName,"worker-manifest.json"));
            if (manifest?.Jobs == null) return false;
            foreach (var job in manifest.Jobs)
            {
                if (job == null || job.DocumentId == Guid.Empty) return false;
                expected.Add(Path.GetFullPath(job.SourcePath));
                expected.Add(Path.GetFullPath(job.OutputPath));
            }
        }
        return payload.All(i => expected.Contains(i.File.FullName));
    }

    private void Job(DirectoryInfo dir)
    {
        var marker = new FileInfo(Path.Combine(dir.FullName, JobMarker));
        var active = Paths.Equals(dir.FullName, System.Threading.Volatile.Read(ref Program.ActiveJob));
        var owned = marker.Exists && Plain(marker) && marker.Length <= 128 && Id(agent) &&
            File.ReadAllText(marker.FullName) == agent + "/" + dir.Name;
        if (marker.Exists && !owned) { report.Skipped++; return; }
        Program.WorkerManifest legacy = null;
        if (!owned)
        {
            // 旧代理只处理路径与任务清单均可核对的本地残留。
            if (dir.FullName.StartsWith(@"\\", StringComparison.Ordinal)) { report.Skipped++; return; }
            legacy = Read<Program.WorkerManifest>(Path.Combine(dir.FullName, "worker-manifest.json"));
            if (legacy?.Jobs == null || legacy.Jobs.Count == 0 || legacy.Jobs.Any(j => j == null ||
                j.DocumentId == Guid.Empty || !Paths.Equals(Path.GetDirectoryName(Path.GetFullPath(j.SourcePath)), Path.Combine(dir.FullName,"sources")) ||
                !Paths.Equals(Path.GetDirectoryName(Path.GetFullPath(j.OutputPath)), Path.Combine(dir.FullName,"outputs"))))
            { report.Skipped++; return; }
        }
        var files = new List<Item>();
        var dirs = new List<DirectoryInfo>();
        if (!Collect(dir, "", files, dirs, n => JobFiles.Contains(n, Paths) ||
            n.StartsWith("sources/", StringComparison.OrdinalIgnoreCase) || n.StartsWith("outputs/", StringComparison.OrdinalIgnoreCase),
            "sources","outputs")) { report.Skipped++; return; }
        var failed = files.Any(i => i.File.Name == "worker-manifest.json" || i.File.Name == "worker-result.json");
        var last = files.Select(i => i.Written).Concat(dirs.Select(d => d.LastWriteTimeUtc)).Max();
        var expired = last < now.AddHours(-options.OrphanHours);
        var residual = files.Where(i => !Paths.Equals(i.File.DirectoryName, dir.FullName) ||
            i.File.Name == "request.zip" || i.File.Name == "response.zip")
            .OrderBy(i => i.File.Name == "request.zip").ToList();
        var diagnostics = files.Except(residual).OrderBy(i => i.File.Name == JobMarker ? 2 : i.File.Name == "worker-manifest.json" ? 1 : 0).ToList();
        var kind = active ? CacheKind.Temporary : CacheKind.Interrupted;
        if (active || !expired || !HasOnlyJobFiles(dir, residual, legacy))
        {
            report.Count(kind, residual.Sum(f => f.Length), false);
            report.Count(failed ? CacheKind.Diagnostics : kind, diagnostics.Sum(f => f.Length), false);
            if (!active && expired) report.Skipped++;
            return;
        }
        if (failed && diagnostics.Any(i => i.Written >= now.AddDays(-options.FailureDays)))
        {
            Process(kind, residual, true, dirs.Where(d => d != dir).ToList());
            Process(CacheKind.Diagnostics, diagnostics, false);
        }
        else
        {
            Process(failed ? CacheKind.Diagnostics : kind, residual.Concat(diagnostics).ToList(), true, dirs);
        }
    }
}
