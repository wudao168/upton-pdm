using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Upton.Pdm.ClientShared;
using Upton.Pdm.Updater;

namespace Upton.Pdm.PreviewAgent;

internal static partial class Program
{
    private static int checking;
    internal static readonly string[] Payload = {
        "Upton.Pdm.PreviewAgent.exe", "Upton.Pdm.PreviewAgent.exe.config",
        "preview-worker/Upton.Pdm.SolidWorks.PreviewWorker.exe", "preview-worker/Upton.Pdm.SolidWorks.PreviewWorker.exe.config",
        "preview-worker/QRCoder.dll", "preview-worker/SolidWorks.Interop.sldworks.dll", "preview-worker/SolidWorks.Interop.swconst.dll",
        "preview-worker/pdfium.dll"
    };

    internal static void ExtractUpdate(string archive, string stage, string version)
    {
        using var zip = ZipFile.OpenRead(archive);
        var expected = Payload.Select(p => "payload/" + p).Concat(new[]{"files.json"}).ToArray();
        if (zip.Entries.Count != expected.Length || zip.Entries.Sum(e => e.Length) > 512L * 1048576 ||
            expected.Any(p => zip.GetEntry(p) == null))
            throw new InvalidDataException("升级文件不完整或超出范围。");
        foreach (var name in expected)
        {
            var path = Path.Combine(stage, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            zip.GetEntry(name).ExtractToFile(path);
            if (name.EndsWith(".exe") && FileVersionInfo.GetVersionInfo(path).FileVersion != version)
                throw new InvalidDataException("代理及转换程序版本不匹配。");
        }
        var manifest = new JavaScriptSerializer().Deserialize<Inventory>(File.ReadAllText(Path.Combine(stage, "files.json")));
        if (manifest?.Version != version || manifest.Files?.Length != Payload.Length ||
            Payload.Any(name => !UpdateDownload.HasExpectedHash(Path.Combine(stage, "payload", name),
                manifest.Files.Single(f => f.Path == name.Replace('/', '\\')).Sha256)))
            throw new InvalidDataException("升级清单与程序不符。");
        using var script = typeof(Program).Assembly.GetManifestResourceStream("UPLM.Preview.UpdateScript");
        using var reader = new StreamReader(script);
        File.WriteAllText(Path.Combine(stage, "Update.ps1"), reader.ReadToEnd(), new UTF8Encoding(true));
    }

    private sealed class Offer
    {
        public string Version { get; set; }
        public string Sha256 { get; set; }
        public string Signature { get; set; }
        public long ExpiresUtcTicks { get; set; }
    }
    private sealed class Inventory
    {
        public string Version { get; set; }
        public Entry[] Files { get; set; }
    }
    private sealed class Entry
    {
        public string Path { get; set; }
        public string Sha256 { get; set; }
    }

    internal static ClientUpdateState VerifyOffer(string json, string agent, Uri channel)
    {
        var data = new JavaScriptSerializer().Deserialize<Offer>(json);
        if (data == null || data.ExpiresUtcTicks <= DateTime.UtcNow.Ticks || data.ExpiresUtcTicks > DateTime.UtcNow.AddDays(1).Ticks) return null;
        var offer = new ClientUpdateState { Version = data.Version, Sha256 = data.Sha256, Signature = data.Signature };
        if (!Version.TryParse(offer?.Version, out var target) || target.Revision < 0 || target.ToString(4) != offer.Version ||
            target <= typeof(Program).Assembly.GetName().Version) return null;
        offer.Component = "preview-agent-" + agent + "-" + data.ExpiresUtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        UpdateDownload.VerifySignature(offer);
        if (!offer.Sha256.All(Uri.IsHexDigit)) throw new InvalidDataException("更新校验值无效。");
        offer.PackageUrl = new Uri(channel, offer.Sha256.ToLowerInvariant() + ".zip").AbsoluteUri;
        return offer;
    }

    internal static string InstalledVersion => typeof(Program).Assembly.GetName().Version.ToString();
    private static readonly object HistoryGate = new object();
    internal static volatile string UpdateStatus = "尚未检查更新";
    internal static string ReadUpdates(AgentOptions options)
    {
        lock (HistoryGate)
        {
            var file = Path.Combine(options.DataDirectory, "updates.log");
            return File.Exists(file) ? File.ReadAllText(file) : "暂无版本更新记录。";
        }
    }

    private static void RememberUpdate(AgentOptions options, string message)
    {
        UpdateStatus = message;
        lock (HistoryGate)
        {
            try
            {
                var file = Path.Combine(options.DataDirectory, "updates.log");
                var old = File.Exists(file) ? File.ReadLines(file).Take(99).ToArray() : Array.Empty<string>();
                if (old.Length > 0 && old[0].EndsWith("   " + message, StringComparison.Ordinal) && !message.StartsWith("本次启动版本")) return;
                File.WriteAllLines(file, new[] { DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "   " + message }.Concat(old));
            }
            catch (Exception ex) { Journal?.Diagnostic(ex.ToString()); }
        }
    }

    private static bool SupportsUpdates(AgentOptions options) => options.AutomaticUpdates && CanInstall(options);
    private static bool CanInstall(AgentOptions options) =>
        options.StartWithWindows && !string.IsNullOrWhiteSpace(options.ChannelOrigin) &&
        string.Equals(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "UPLM Preview Agent"),
            StringComparison.OrdinalIgnoreCase) &&
        typeof(Program).Assembly.GetManifestResourceInfo("UPLM.Update.PublicKey") != null;

    private static Uri UpdateChannel(string origin) => new Uri(origin.TrimEnd('/') + "/updates/preview-agent/");

    internal static async Task<bool> TestUpdateServerAsync(string origin)
    {
        try
        {
            using var http = new HttpClient(PlmTransport.Create())
                { MaxResponseContentBufferSize = 32768, Timeout = TimeSpan.FromSeconds(5) };
            var channel = UpdateChannel(origin);
            using var response = await http.GetAsync(new Uri(channel, AgentId + ".json"));
            if (response.StatusCode == HttpStatusCode.NotFound) return true; // 尚未向本机开放更新
            if (!response.IsSuccessStatusCode) return false;
            var text = await response.Content.ReadAsStringAsync();
            var data = new JavaScriptSerializer().Deserialize<Offer>(text);
            if (data?.Signature == null || data.Sha256 == null || data.Version == null) return false;
            VerifyOffer(text, AgentId, channel);
            return true;
        }
        catch (Exception ex) { Journal.Diagnostic(ex.ToString()); return false; }
    }

    // 每个已签名包只自动补试一次，且必须有脚本核验过的回退结果。
    internal static string RetryBlock(string marker, string version, bool manual, DateTime now, out int attempts)
    {
        attempts = 0;
        var file = new FileInfo(marker);
        if (!file.Exists) return null;
        const string repair = "上次切换结果未确认，请使用完整安装包修复，保留原配置。";
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > 128) return repair;
        var lines = File.ReadAllLines(marker);
        if (lines.Length != 3 || lines[0] != version || !int.TryParse(lines[1], out attempts) ||
            attempts < 1 || attempts >= int.MaxValue || lines[2] != "restored") return repair;
        if (!manual && attempts >= 2) return "已恢复原版本。自动重试已用完，请查看更新记录，排除原因后点立即更新。";
        if (now - file.LastWriteTimeUtc < TimeSpan.FromMinutes(1)) return "已恢复原版本，等待一分钟后可重试。";
        return null;
    }

    internal static void WriteAttempt(string marker, string version, int count, string state)
    {
        var temp = marker + "." + Guid.NewGuid().ToString("N");
        File.WriteAllLines(temp, new[] { version, count.ToString(System.Globalization.CultureInfo.InvariantCulture), state });
        if (File.Exists(marker)) File.Replace(temp, marker, null);
        else File.Move(temp, marker);
    }

    internal static async Task CheckForUpdateAsync(AgentOptions options, bool manual = false, bool install = true)
    {
        lock (RuntimeGate)
        {
            if (inspectingCache) { if (manual) UpdateStatus = "正在检查缓存，请稍后再试。"; return; }
            if (Interlocked.Exchange(ref checking, 1) != 0) return;
        }
        try
        {
            var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            if (!manual && !SupportsUpdates(options)) return;
            if (!AgentOptions.TryAddress(options.ChannelOrigin, out var origin))
            { UpdateStatus = "请先保存有效的更新服务器地址。"; return; }
            var channel = UpdateChannel(origin);
            UpdateStatus = "正在检查本机的签名更新…";
            using var client = new HttpClient(PlmTransport.Create())
                { MaxResponseContentBufferSize = 32768, Timeout = TimeSpan.FromSeconds(15) };
            var url = new Uri(channel, AgentId + ".json");
            using var response = await client.GetAsync(url);
            if (response.StatusCode == HttpStatusCode.NotFound)
            { UpdateStatus = "当前没有为本机发布的更新。"; return; }
            response.EnsureSuccessStatusCode();
            var offer = VerifyOffer(await response.Content.ReadAsStringAsync(), AgentId, channel);
            if (options != Options || SettingsPending) { UpdateStatus = "设置已变化，请重新检查。"; return; }
            if (offer == null) { UpdateStatus = "当前没有可安装的更高版本。"; return; }
            UpdateStatus = "本机可用版本 " + offer.Version;

            if (!install) return;
            if (!CanInstall(options))
            { UpdateStatus += "，安装需要标准目录、签名公钥和登录启动任务。"; return; }
            if (Busy || Paused || !SpaceAvailable(options))
            { UpdateStatus += "，请在恢复接单、空间充足且空闲时更新。"; return; }
            var cache = Directory.CreateDirectory(Path.Combine(root, ".preview-updates")).FullName;
            var package = Path.Combine(cache, offer.Sha256 + ".zip");
            var marker = package + ".attempted";
            if (!AgentCache.SafeDirectory(new DirectoryInfo(cache))) throw new IOException("更新缓存路径异常。");
            var blocked = RetryBlock(marker, offer.Version, manual, DateTime.UtcNow, out var attempts);
            if (blocked != null)
            {
                UpdateStatus = blocked;
                if (manual) RememberUpdate(options, blocked);
                return;
            }
            UpdateStatus = "正在下载并校验 " + offer.Version + "…";

            var owner = package + ".owner";
            if (!File.Exists(owner)) File.WriteAllText(owner, AgentId + "/" + offer.Sha256);
            UpdateDownload.Fetch(offer, package, _ => { });
            // 下载期间可能已撤销本机的升级批次。
            var current = VerifyOffer(await client.GetStringAsync(url), AgentId, channel);
            if (current?.Signature != offer.Signature) { UpdateStatus = "更新批次已变动，本次不安装。"; return; }
            lock (RuntimeGate)
            {
                if (Busy || Paused || ExitRequested || SettingsPending || options != Options ||
                    Volatile.Read(ref activeClients) != 0 || !SpaceAvailable(options))
                { UpdateStatus = "更新已下载，待空闲后重新核对。"; return; }
                Updating = true;
            }
            var stage = Path.Combine(cache, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            File.WriteAllText(Path.Combine(stage, ".uplm-stage"), AgentId + "/" + Path.GetFileName(stage));
            ExtractUpdate(package, stage, offer.Version);
            RememberUpdate(options, "开始切换 " + InstalledVersion + " → " + offer.Version + "（第 " + (attempts + 1) + " 次）");
            Journal.Log("信息", UpdateStatus);
            Worker.Close();
            WriteAttempt(marker, offer.Version, attempts + 1, "pending");
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            using var process = Process.Start(new ProcessStartInfo(shell,
                "-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File \"" + Path.Combine(stage, "Update.ps1") + "\" -InstallRoot \"" + root + "\" -Launch -PackageHash " + offer.Sha256)
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = stage });
            if (!process.WaitForExit(300000) || process.ExitCode != 0)
                throw new InvalidOperationException("升级任务未正常结束，请检查任务计划和备份记录。");
        }
        catch (Exception ex)
        {
            Journal.Diagnostic(ex.ToString());
            RememberUpdate(options, "更新未完成，请查看更新记录。若切换结果未确认，请用完整安装包修复。");
            Journal.Log("警告", UpdateStatus);
        }
        finally { Updating = false; Interlocked.Exchange(ref checking, 0); }
    }
}
