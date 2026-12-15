using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Upton.Pdm.PreviewAgent.Setup;

/// <summary>
/// 转图代理的一键安装/卸载：解包 → 写配置 → 放通防火墙 → 注册开机自启 → 启动 → 验证 /health → 代理独立申请接入。
/// </summary>
internal sealed class SetupRunner
{
    private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    private readonly Action<string> log;
    private readonly SetupOptions options;
    public SetupRunner(SetupOptions options, Action<string> log)
    {
        this.options = options;
        this.log = log ?? (_ => { });
    }

    private sealed class AgentStatus { public bool Updating { get; set; } public string WorkerPath { get; set; } public string Name { get; set; } public string Machine { get; set; } public bool Busy { get; set; } public bool? Processing { get; set; } public int Queued { get; set; } public string CurrentTask { get; set; } public bool SolidWorksRunning { get; set; } public int SolidWorksPid { get; set; } public string ConversionStage { get; set; } public int Completed { get; set; } public int Total { get; set; } public string ProgressUpdatedAt { get; set; } }
    public async Task<bool> InstallAsync()
    {
        if (File.Exists(Path.Combine(options.InstallDirectory, "PdmPreviewAgent.json")))
            return await RepairAsync();
        ValidateInstallDirectory(false);
        if (options.Port < 1 || options.Port > 65535) throw new InvalidOperationException("代理端口必须在1到65535之间。");
        if (options.TimeoutMinutes < 1 || options.TimeoutMinutes > 120) throw new InvalidOperationException("转换超时必须在1到120分钟之间。");
        var serverUrl = options.ServerUrl.Trim().TrimEnd('/');
        if (!options.LocalOnly)
        {
            if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var serverUri) || serverUri.Scheme is not ("http" or "https"))
                throw new InvalidOperationException("请填写 http:// 或 https:// 开头的完整 PLM 地址。");
            if (serverUri.UserInfo.Length != 0 || serverUri.Query.Length != 0 || serverUri.Port < 1 ||
                (serverUri.Fragment.Length > 0 && !Guid.TryParse(serverUri.Fragment.Substring(1), out _)))
                throw new InvalidOperationException("请从 PLM 转图服务器设置复制接入地址。");
        }
        else serverUrl = "";
        options.ServerUrl = serverUrl;
        if (string.IsNullOrWhiteSpace(options.Token)) options.Token = SetupOptions.GenerateToken();
        var agentDirectory = options.InstallDirectory;
        log($"安装目录：{agentDirectory}");

        VerifyTaskOwnership();
        if (System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == options.Port))
            throw new InvalidOperationException("本机代理端口已被占用，请选择空闲端口后再安装。");
        log("1/5 释放转图代理文件…");
        ExtractPayload(agentDirectory);
        log($"1/5 已释放 {EnumeratePayload().Count()} 个文件。");

        log("2/5 写入转图代理配置…");
        WriteAgentConfiguration(agentDirectory);

        log("3/5 放通防火墙端口…");
        var agentExe = Path.Combine(agentDirectory, WindowsIntegration.Agent);
        new WindowsIntegration(agentDirectory).Register();
        ConfigureFirewall(options.Port);

        log("4/5 注册开机自启…");
        RunTool("schtasks", $"/Delete /TN \"{SetupOptions.DefaultTaskName}\" /F");
        var task = RunTool("schtasks", $"/Create /TN \"{SetupOptions.DefaultTaskName}\" /TR \"\\\"{agentExe}\\\" --startup\" /SC ONLOGON /IT /RL HIGHEST /F");
        if (task.ExitCode != 0) { RecordDiagnostic(task.Output); throw new InvalidOperationException("代理登录启动任务创建失败，请检查管理员权限及Windows任务计划服务后重试。"); }
        RunTool("schtasks", $"/Delete /TN \"{SetupOptions.DefaultTaskName} Manager\" /F");

        log("5/5 启动转图代理…");
        var supervised = RunTool("powershell.exe", "-NoProfile -NonInteractive -Command \""
            + "$ErrorActionPreference='Stop';$t=Get-ScheduledTask -TaskName '" + SetupOptions.DefaultTaskName
            + "';$s=$t.Settings;$s.ExecutionTimeLimit='PT0S';$s.RestartInterval='PT1M';$s.RestartCount=3;"
            + "Set-ScheduledTask -TaskName $t.TaskName -Settings $s|Out-Null;Start-ScheduledTask -TaskName $t.TaskName\"");
        if (supervised.ExitCode != 0) { RecordDiagnostic(supervised.Output); throw new InvalidOperationException("设置代理自动恢复失败，请检查任务计划服务。"); }
        var health = await WaitForHealthAsync(agentExe);
        if (health is null) throw new InvalidOperationException($"转图代理启动后 /health 探测失败，请查看 {Path.Combine(agentDirectory, "setup.log")} 与代理窗口输出。");
        log($"5/5 代理已就绪：机器 {health.Machine}，转换程序存在={health.WorkerExists}");
        if (!health.WorkerExists) throw new InvalidOperationException("代理未找到 SolidWorks 转换程序，请检查安装目录下的 preview-worker 子目录。");

        log(options.LocalOnly ? "本机安装完成，请在工作台设置 PLM 地址。" : "代理将自动申请接入，等待 PLM 审批。");
        return true;
    }

    public Task<bool> UpgradeAsync() => RestoreAsync(false);
    public Task<bool> RepairAsync() => RestoreAsync(true);

    private async Task<bool> RestoreAsync(bool repair)
    {
        ValidateInstallDirectory(true, repair);
        var system = new WindowsIntegration(options.InstallDirectory);
        var expected = typeof(SetupRunner).Assembly.GetName().Version;
        foreach (var relative in new[] { WindowsIntegration.Agent, @"preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe" })
        {
            var installed = Path.Combine(options.InstallDirectory, relative);
            if (File.Exists(installed) && Version.TryParse(FileVersionInfo.GetVersionInfo(installed).FileVersion, out var version) && version > expected)
                throw new InvalidOperationException("已安装的程序版本较新，请使用匹配或更新的完整安装包修复，避免回退。");
        }
        var configuration = Path.Combine(options.InstallDirectory, "PdmPreviewAgent.json");
        if (!File.Exists(configuration)) throw new InvalidOperationException("目标目录未安装转图代理，请先使用“安装并申请接入”，或选择正确的安装目录。");
        var hash = ConnectionConfigurationHash(configuration);
        var extractionRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "UPLM-PreviewAgent-Setup"));
        var temporary = Path.Combine(extractionRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            log("1/3 校验安装文件，保留现有服务器、端口及访问令牌…");
            ExtractPayload(Path.Combine(temporary, "payload"));
            var assembly = Assembly.GetExecutingAssembly();
            foreach (var name in new[] { "Update-PreviewAgent.ps1", "files.json" })
                using (var source = assembly.GetManifestResourceStream("upgrade." + name))
                using (var target = File.Create(Path.Combine(temporary, name)))
                {
                    if (source == null) throw new InvalidOperationException("安装包缺少升级校验文件，请使用完整安装包重试。");
                    source.CopyTo(target);
                }
            log(repair ? "2/3 修复程序文件和登录任务，保留原有启动设置…" : "2/3 更新代理和转换程序，失败自动恢复原文件和任务…");
            var script = Path.Combine(temporary, "Update-PreviewAgent.ps1");
            var result = await Task.Run(() => RunTool("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script
                + "\" -InstallRoot \"" + options.InstallDirectory + "\" -PreserveProcessId " + Process.GetCurrentProcess().Id
                + (repair ? " -Repair" : options.DedicatedConversionHost ? " -EnableDedicatedRecovery -RecoverBlockedStartup" : ""), Encoding.UTF8));
            File.WriteAllText(Path.Combine(options.InstallDirectory, "upgrade-installer.log"), Upton.Pdm.ClientShared.ClientLogRedaction.Clean(result.Output), new UTF8Encoding(false));
            if (result.ExitCode != 0)
            {
                if (result.Output.Contains("仍在执行或排队") || result.Output.Contains("自动更新正在进行"))
                    throw new InvalidOperationException("代理正在转图、排队或更新，请等任务完成后再试。");
                throw new InvalidOperationException((repair ? "修复" : "升级") + "未完成，请检查代理状态、启动任务和安装目录内的 upgrade-installer.log 日志。");
            }
            if (ConnectionConfigurationHash(configuration) != hash) throw new InvalidOperationException("升级后的原连接配置校验不一致，请检查备份配置后重试。");
            system.Register();
            if (repair) ConfigureFirewall(ReadLocalSettings().Port);
            log(repair ? "3/3 修复完成，已保留连接配置并恢复桌面和开始菜单入口。" : "3/3 升级完成，原连接配置已保留。");
            return true;
        }
        finally
        {
            // Only this invocation's randomly named extraction directory is removed.
            if (Directory.Exists(temporary) && Path.GetFullPath(temporary).StartsWith(extractionRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) Directory.Delete(temporary, true);
        }
    }

    private static string ConnectionConfigurationHash(string path)
    {
        var values = Serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
        values.Remove("DedicatedConversionHost");
        using (var input = new MemoryStream(Encoding.UTF8.GetBytes(Serializer.Serialize(new SortedDictionary<string, object>(values, StringComparer.Ordinal)))))
        using (var algorithm = System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(algorithm.ComputeHash(input));
    }

    public async Task<bool> UninstallAsync()
    {
        ValidateInstallDirectory(true);
        VerifyTaskOwnership();
        log("1/5 检查代理是否正在处理任务…");
        await EnsureIdleAsync();
        log("2/5 停止本机代理并移除启动项…");
        RemoveTasks();
        StopAgentProcesses();
        StopInstalledManagerAndWorker();
        log("3/5 删除防火墙规则…");
        RunTool("netsh", $"advfirewall firewall delete rule name=\"{SetupOptions.FirewallRuleName}\"");
        log("4/5 本机卸载保留 PLM 登记，退役时请在 PLM 中停用该主机。");
        log("5/5 移除程序文件、桌面和开始菜单入口，保留连接配置、备份和历史记录…");
        RemoveProgramFiles(new WindowsIntegration(options.InstallDirectory));
        log("卸载完成。");
        return true;
    }

    private void RemoveProgramFiles(WindowsIntegration system)
    {
        system.ValidateOwner();
        var root = options.InstallDirectory;
        foreach (var file in EnumeratePayload())
        {
            var path = Path.Combine(root, file.RelativeDirectory, file.FileName);
            if (File.Exists(path)) File.Delete(path);
        }
        var workerDirectory = Path.Combine(root, "preview-worker");
        if (Directory.Exists(workerDirectory) && !Directory.EnumerateFileSystemEntries(workerDirectory).Any())
            Directory.Delete(workerDirectory);
        var manager = Path.Combine(root, WindowsIntegration.Manager);
        system.Remove();
        if (WindowsIntegration.Same(manager, Assembly.GetExecutingAssembly().Location))
        {
            // 使用独立文件名延迟清理，避免本次卸载在重启时误删重新安装的程序。
            var retired = manager + "." + Guid.NewGuid().ToString("N") + ".old";
            File.Move(manager, retired);
            if (!MoveFileEx(retired, null, 4))
                log("当前维护文件已停用，退出后可手动清理安装目录中本次生成的 .old 文件。");
        }
        else File.Delete(manager);
    }

    private void ValidateInstallDirectory(bool requireInstalled, bool repair = false)
    {
        if (string.IsNullOrWhiteSpace(options.InstallDirectory) || !Path.IsPathRooted(options.InstallDirectory))
            throw new InvalidOperationException("请选择转图代理的独立安装文件夹，例如 C:\\Program Files\\UPLM Preview Agent。");
        var root = Path.GetFullPath(options.InstallDirectory).TrimEnd('\\', '/');
        var protectedRoots = new[] { Path.GetPathRoot(root), Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };
        if (protectedRoots.Any(path => !string.IsNullOrWhiteSpace(path) && string.Equals(root, path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("不能使用磁盘根目录或系统公共目录，请选择转图代理的独立安装文件夹。");
        var system = new WindowsIntegration(root);
        system.ValidateOwner();
        for (var folder = new DirectoryInfo(root); folder != null; folder = folder.Parent)
            if (folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("安装路径中存在目录链接，请选择真实的独立安装目录。");
        var worker = Path.Combine(root, "preview-worker");
        if (Directory.Exists(worker) && (File.GetAttributes(worker) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("转换程序目录为链接，请先核对目录。");
        var installed = File.Exists(Path.Combine(root, WindowsIntegration.Agent));
        var configured = File.Exists(Path.Combine(root, "PdmPreviewAgent.json"));
        if (requireInstalled && !WindowsIntegration.Same(root, system.RegisteredDirectory) && !(configured && (installed || repair)))
            throw new InvalidOperationException("未找到已安装的代理，请核对原安装目录或使用完整安装包。");
        if (!requireInstalled && Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new InvalidOperationException("目标目录已有文件，请选择空目录，已有代理请选择修复或升级。");
        options.InstallDirectory = root;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);

    private static List<ManifestResource> EnumeratePayload()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resources = new List<ManifestResource>();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (name.StartsWith("payload.worker.", StringComparison.Ordinal))
                resources.Add(new ManifestResource(name, "preview-worker", name.Substring("payload.worker.".Length)));
            else if (name.StartsWith("payload.agent.", StringComparison.Ordinal))
                resources.Add(new ManifestResource(name, string.Empty, name.Substring("payload.agent.".Length)));
        }
        return resources;
    }

    private void ExtractPayload(string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        Directory.CreateDirectory(Path.Combine(targetDirectory, "preview-worker"));
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var resource in EnumeratePayload())
        {
            var target = Path.Combine(targetDirectory, resource.RelativeDirectory, resource.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            using (var source = assembly.GetManifestResourceStream(resource.Name))
            using (var file = File.Create(target))
            {
                if (source is null) throw new InvalidOperationException($"安装包缺少资源 {resource.Name}。");
                source.CopyTo(file);
            }
        }
    }

    private void WriteAgentConfiguration(string agentDirectory)
    {
        var configuration = new Dictionary<string, object>
        {
            ["Port"] = options.Port,
            ["RequireApproval"] = true,
            ["ServerUrl"] = options.ServerUrl,
            ["ShowMainWindow"] = true,
            ["CloseToTray"] = true,
            ["StartWithWindows"] = true,
            ["DedicatedConversionHost"] = options.DedicatedConversionHost,
            ["Name"] = options.Name,
            ["BindAddress"] = "0.0.0.0",
            ["Token"] = options.Token,
            ["WorkerPath"] = options.WorkerPath ?? string.Empty,
            ["WorkRoot"] = options.WorkRoot ?? string.Empty,
            ["TimeoutMinutes"] = options.TimeoutMinutes
        };
        File.WriteAllText(Path.Combine(agentDirectory, "PdmPreviewAgent.json"), Serializer.Serialize(configuration), new UTF8Encoding(false));
    }

    private sealed class LocalSettings
    {
        public int Port { get; set; } = 5199;
        public string BindAddress { get; set; }
    }

    private LocalSettings ReadLocalSettings()
    {
        var root = options.InstallDirectory + "\\";
        var config = Serializer.Deserialize<LocalSettings>(File.ReadAllText(Path.Combine(root, "PdmPreviewAgent.json")));
        using var hash = System.Security.Cryptography.SHA256.Create();
        var id = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(root.ToLowerInvariant()))).Replace("-", "").Substring(0, 16);
        var preferences = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UPLM", "preview-agent", id, "settings.json");
        if (File.Exists(preferences))
        {
            var values = Serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(preferences));
            if (values.TryGetValue("Port", out var port) && port is int number) config.Port = number;
        }
        if (config.Port < 1 || config.Port > 65535) throw new InvalidOperationException("本机代理端口无效，请核对原配置。");
        return config;
    }

    private void ConfigureFirewall(int port)
    {
        RunTool("netsh", $"advfirewall firewall delete rule name=\"{SetupOptions.FirewallRuleName}\"");
        var result = RunTool("netsh", $"advfirewall firewall add rule name=\"{SetupOptions.FirewallRuleName}\" dir=in action=allow protocol=TCP localport={port} program=\"{Path.Combine(options.InstallDirectory, WindowsIntegration.Agent)}\"");
        if (result.ExitCode != 0) { RecordDiagnostic(result.Output); throw new InvalidOperationException("防火墙规则添加失败，请检查系统防火墙服务后重新修复。"); }
    }

    private async Task EnsureIdleAsync()
    {
        if (!IsProcessRunning(Path.Combine(options.InstallDirectory, WindowsIntegration.Agent))) return;
        var settings = ReadLocalSettings();
        var host = string.IsNullOrWhiteSpace(settings.BindAddress) || settings.BindAddress is "0.0.0.0" or "::" or "*" or "+"
            ? "127.0.0.1" : settings.BindAddress;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
        var status = Serializer.Deserialize<AgentStatus>(await client.GetStringAsync(new UriBuilder("http", host, settings.Port, "/health").Uri));
        if (status == null || !WindowsIntegration.Same(status.WorkerPath, Path.Combine(options.InstallDirectory, "preview-worker", "Upton.Pdm.SolidWorks.PreviewWorker.exe")))
            throw new InvalidOperationException("无法确认本机代理状态，请等待任务结束并退出代理后再操作。");
        if (status.Updating || (status.Processing ?? status.Busy) || status.Queued > 0)
            throw new InvalidOperationException("代理正在更新、转换或排队，请等任务完成后再卸载。");
    }

    private void VerifyTaskOwnership()
    {
        foreach (var suffix in new[] { "", " Manager" })
        {
            var task = RunTool("schtasks", $"/Query /TN \"{SetupOptions.DefaultTaskName + suffix}\" /XML");
            if (task.ExitCode != 0) continue;
            var doc = new System.Xml.XmlDocument { XmlResolver = null };
            doc.LoadXml(task.Output);
            var command = doc.SelectSingleNode("//*[local-name()='Exec']/*[local-name()='Command']")?.InnerText.Trim('"');
            if (!WindowsIntegration.Same(command, Path.Combine(options.InstallDirectory, suffix.Length == 0 ? WindowsIntegration.Agent : WindowsIntegration.Manager)))
                throw new InvalidOperationException("本机已有指向其他目录的转图启动任务，请核对安装位置。");
        }
    }

    private void RemoveTasks()
    {
        foreach (var suffix in new[] { "", " Manager" })
        {
            var name = SetupOptions.DefaultTaskName + suffix;
            if (RunTool("schtasks", $"/Query /TN \"{name}\"").ExitCode != 0) continue;
            RunTool("schtasks", $"/End /TN \"{name}\"");
            if (RunTool("schtasks", $"/Delete /TN \"{name}\" /F").ExitCode != 0)
                throw new InvalidOperationException("无法移除代理的登录任务，请核对 Windows 任务计划权限。");
        }
        using var startup = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
        if (startup?.GetValue(SetupOptions.DefaultTaskName) is string value &&
            value.Equals("\"" + Path.Combine(options.InstallDirectory, WindowsIntegration.Agent) + "\" --startup", StringComparison.OrdinalIgnoreCase))
            startup.DeleteValue(SetupOptions.DefaultTaskName, false);
    }

    private void StopAgentProcesses()
    {
        var agentExe = Path.Combine(options.InstallDirectory, "Upton.Pdm.PreviewAgent.exe");
        foreach (var process in Process.GetProcessesByName("Upton.Pdm.PreviewAgent"))
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName, agentExe, StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill();
                    process.WaitForExit(10000);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private void StopInstalledManagerAndWorker()
    {
        var paths = new[] { Path.Combine(options.InstallDirectory, "UplmPreviewAgentSetup.exe"),
            Path.Combine(options.InstallDirectory, "preview-worker", "Upton.Pdm.SolidWorks.PreviewWorker.exe") };
        foreach (var name in new[] { "UplmPreviewAgentSetup", "Upton.Pdm.SolidWorks.PreviewWorker" })
        foreach (var process in Process.GetProcessesByName(name))
        {
            if (process.Id == Process.GetCurrentProcess().Id) continue;
            if (!paths.Any(path => string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase))) continue;
            if (name == "Upton.Pdm.SolidWorks.PreviewWorker" && process.WaitForExit(3000)) continue;
            process.Kill();
            process.WaitForExit(10000);
        }
    }

    private async Task<HealthResult> WaitForHealthAsync(string agentExe)
    {
        using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) })
        {
            for (var attempt = 1; attempt <= 20; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt == 1 ? 2 : 1));
                try
                {
                    var json = await client.GetStringAsync($"http://127.0.0.1:{options.Port}/health");
                    var result = Serializer.Deserialize<HealthResult>(json);
                    if (result is not null && string.Equals(result.Status, "ok", StringComparison.OrdinalIgnoreCase) && IsProcessRunning(agentExe)) return result;
                }
                catch (Exception)
                {
                    if (!IsProcessRunning(agentExe)) return null;
                }
            }
        }
        return null;
    }

    private static bool IsProcessRunning(string agentExe) =>
        Process.GetProcessesByName("Upton.Pdm.PreviewAgent").Any(process =>
        {
            try { return string.Equals(process.MainModule?.FileName, agentExe, StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }
        });

    /// <summary>把 HttpRequestException 里的内层原因（拒绝连接/超时/DNS）取出来，便于排查。</summary>
    internal static string Describe(Exception exception)
    {
        if (exception is UnauthorizedAccessException) return "权限不足，请以管理员身份运行，并检查安装目录的读写权限。";
        if (exception is IOException) return "文件读写未完成，请检查文件是否被占用、目录权限和磁盘空间后重试。";
        if (exception is HttpRequestException) return "无法连接PLM服务器，请检查服务器地址、网络和防火墙后重试。";
        if (!(exception is OperationCanceledException) && (exception.Message == null || !exception.Message.Any(value => value >= '\u4e00' && value <= '\u9fff')
            || exception.Message.Contains("Exception") || exception.Message.Contains("System."))) return "操作未完成，请检查输入信息和安装日志后重试。";
        var messages = new List<string>();
        for (var current = exception; current != null; current = current.InnerException)
        {
            var message = current is System.Threading.Tasks.TaskCanceledException || current is OperationCanceledException
                ? "连接超时（可能被防火墙拦截或地址不可达）"
                : current.Message?.Trim();
            if (!string.IsNullOrWhiteSpace(message) && message.Any(value => value >= '\u4e00' && value <= '\u9fff') && !messages.Contains(message)) messages.Add(message);
        }
        return string.Join(" ← ", messages);
    }

    internal static void RecordDiagnostic(string text)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UPLM");
        Directory.CreateDirectory(directory);
        File.AppendAllText(Path.Combine(directory, "preview-agent-setup-diagnostics.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            + " " + Upton.Pdm.ClientShared.ClientLogRedaction.Clean(text) + Environment.NewLine, Encoding.UTF8);
    }

    private static ToolResult RunTool(string fileName, string arguments, Encoding encoding = null)
    {
        var tools = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var executable = fileName == "powershell.exe" ? Path.Combine(tools, "WindowsPowerShell", "v1.0", fileName)
            : Path.Combine(tools, fileName + ".exe");
        var startInfo = new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (encoding != null) { startInfo.StandardOutputEncoding = encoding; startInfo.StandardErrorEncoding = encoding; }
        using (var process = Process.Start(startInfo))
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            return new ToolResult(process.ExitCode, (stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult()).Trim());
        }
    }

    private sealed class ManifestResource
    {
        public ManifestResource(string name, string relativeDirectory, string fileName)
        {
            Name = name;
            RelativeDirectory = relativeDirectory;
            FileName = fileName;
        }

        public string Name { get; }
        public string RelativeDirectory { get; }
        public string FileName { get; }
    }

    private sealed class ToolResult
    {
        public ToolResult(int exitCode, string output)
        {
            ExitCode = exitCode;
            Output = output;
        }

        public int ExitCode { get; }
        public string Output { get; }
    }

    private sealed class HealthResult
    {
        public string Status { get; set; }
        public string Machine { get; set; }
        public bool WorkerExists { get; set; }
    }
}
