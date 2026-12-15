using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Web.Script.Serialization;

namespace Upton.Pdm.PreviewAgent;

/// <summary>
/// 转图代理配置：默认读取程序目录下的 PdmPreviewAgent.json，也可用命令行参数覆盖。
/// 用法：Upton.Pdm.PreviewAgent.exe [--port 5199] [--token xxx] [--worker 路径] [--timeout 30] [--workRoot 路径]
/// </summary>
public sealed class AgentOptions
{
    public int Port { get; set; } = 5199;
    public string Name { get; set; } = Environment.MachineName;
    public bool RequireApproval { get; set; }
    public string EnrollmentCompany { get; set; }
    internal string EnrollmentAddress => ServerUrl + (string.IsNullOrEmpty(EnrollmentCompany) ? "" : "#" + EnrollmentCompany);
    internal static bool TryEnrollment(string text, out string origin, out string company)
    {
        company = null;
        origin = null;
        var parts = (text ?? "").Trim().Split('#');
        if (parts.Length > 2 || !TryAddress(parts[0], out origin)) return false;
        if (parts.Length == 1) return true;
        if (!Guid.TryParse(parts[1], out var id) || id == Guid.Empty) return false;
        company = id.ToString("D");
        return true;
    }
    public string ServerUrl { get; set; } = string.Empty;
    public string AdvertisedIp { get; set; } = string.Empty;
    public bool FollowPlmUpdates { get; set; } = true;
    public string UpdateServerUrl { get; set; } = string.Empty;
    public bool AutomaticUpdates { get; set; } = true;
    internal string ChannelOrigin => FollowPlmUpdates ? ServerUrl : UpdateServerUrl;

    internal static bool TryAddress(string value, out string normalized)
    {
        normalized = null;
        var text = (value ?? "").Trim();
        if (text.Length > 500 || text.Any(char.IsControl) || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != "http" && uri.Scheme != "https") || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Port < 1) return false;
        normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }
    public int UpdateCheckMinutes { get; set; } = 15;
    public int TransferIdleSeconds { get; set; } = 120;
    public int WorkerIdleMinutes { get; set; } = 30;
    public int MaxWorkerMemoryMb { get; set; } = 8192;
    public int OrphanHours { get; set; } = 24;
    public int FailureDays { get; set; } = 7;
    public int BackupCount { get; set; } = 2;
    public int CleanupMinutes { get; set; } = 10;
    public int CacheLimitGb { get; set; } = 20;
    public int CleanupFreeSpaceMb { get; set; } = 10240;
    public bool CustomCachePolicy { get; set; }
    public int ResultRetentionMinutes { get; set; } = 60;
    public int WarningFreeSpaceMb { get; set; } = 5120;
    public int StallWarningMinutes { get; set; } = 10;
    public int OfflineWarningSeconds { get; set; } = 120;
    public int FailureWarningCount { get; set; } = 3;
    public int MinimumFreeSpaceMb { get; set; } = 1024;
    public int HistoryRetentionDays { get; set; } = 30;
    public bool StartWithWindows { get; set; } = true;
    public bool ShowMainWindow { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool DedicatedConversionHost { get; set; }
    internal string DataDirectory { get; set; }

    public string BindAddress { get; set; } = "0.0.0.0";

    public string Token { get; set; } = string.Empty;

    public string WorkerPath { get; set; } = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "preview-worker", "Upton.Pdm.SolidWorks.PreviewWorker.exe");

    public int TimeoutMinutes { get; set; } = 30;

    /// <summary>单个转换请求（zip）大小上限，默认 1GB。</summary>
    public long MaxRequestBytes { get; set; } = 1073741824L;

    public string WorkRoot { get; set; } = Path.Combine(Path.GetTempPath(), "UPTON-PLM", "preview-agent");

    /// <summary>追加给转换程序的参数（预留，默认无）。</summary>
    public List<string> WorkerArguments { get; set; } = new List<string>();
    internal IEnumerable<string> ConversionArguments => WorkerArguments.Concat(DedicatedConversionHost ? new[] { "--dedicated-host" } : Array.Empty<string>());

    public static AgentOptions Load(string[] args)
    {
        var options = new AgentOptions();
        using (var hash = SHA256.Create())
            options.DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UPLM", "preview-agent",
                BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(AppDomain.CurrentDomain.BaseDirectory.ToLowerInvariant()))).Replace("-", "").Substring(0, 16));
        var overrides = ParseArguments(args);
        if (overrides.TryGetValue("dataroot", out var dataRoot)) options.DataDirectory = Path.GetFullPath(dataRoot);
        var configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PdmPreviewAgent.json");
        if (File.Exists(configPath))
        {
            var json = new JavaScriptSerializer().Deserialize<AgentOptions>(File.ReadAllText(configPath, Encoding.UTF8));
            if (json != null)
            {
                if (!string.IsNullOrWhiteSpace(json.Name)) options.Name = json.Name.Trim();
                if (!string.IsNullOrWhiteSpace(json.Token)) options.Token = json.Token.Trim();
                if (!string.IsNullOrWhiteSpace(json.WorkerPath)) options.WorkerPath = json.WorkerPath.Trim();
                if (!string.IsNullOrWhiteSpace(json.WorkRoot)) options.WorkRoot = json.WorkRoot.Trim();
                if (json.TimeoutMinutes > 0) options.TimeoutMinutes = json.TimeoutMinutes;
                if (json.Port > 0) options.Port = json.Port;
                if (!string.IsNullOrWhiteSpace(json.BindAddress)) options.BindAddress = json.BindAddress.Trim();
                if (json.MaxRequestBytes > 0) options.MaxRequestBytes = json.MaxRequestBytes;
                if (json.WorkerArguments != null && json.WorkerArguments.Count > 0) options.WorkerArguments = json.WorkerArguments;
                options.RequireApproval = json.RequireApproval;
                options.ServerUrl = json.ServerUrl ?? string.Empty;
                options.HistoryRetentionDays = json.HistoryRetentionDays;
                options.AdvertisedIp = json.AdvertisedIp;
                options.FollowPlmUpdates = json.FollowPlmUpdates;
                options.UpdateServerUrl = json.UpdateServerUrl;
                options.AutomaticUpdates = json.AutomaticUpdates;
                options.UpdateCheckMinutes = json.UpdateCheckMinutes;
                options.TransferIdleSeconds = json.TransferIdleSeconds;
                options.WorkerIdleMinutes = json.WorkerIdleMinutes;
                options.MaxWorkerMemoryMb = json.MaxWorkerMemoryMb;
                options.CopyCachePolicy(json);
                options.StallWarningMinutes = json.StallWarningMinutes;
                options.OfflineWarningSeconds = json.OfflineWarningSeconds;
                options.FailureWarningCount = json.FailureWarningCount;
                options.StartWithWindows = json.StartWithWindows;
                options.ShowMainWindow = json.ShowMainWindow;
                options.CloseToTray = json.CloseToTray;
                options.DedicatedConversionHost = json.DedicatedConversionHost;
            }
        }
        var preferences = Path.Combine(options.DataDirectory, "settings.json");
        if (File.Exists(preferences))
        {
            var raw = File.ReadAllText(preferences, Encoding.UTF8);
            var serializer = new JavaScriptSerializer();
            var saved = serializer.Deserialize<AgentOptions>(raw);
            if (saved != null)
            {
                saved.DataDirectory = options.DataDirectory;
                saved.RequireApproval |= options.RequireApproval;
                // The installed worker is upgraded in place; user preferences must not pin an old binary.
                var fields = serializer.Deserialize<Dictionary<string,object>>(raw);
                if (!fields.ContainsKey(nameof(AutomaticUpdates))) saved.AutomaticUpdates = options.AutomaticUpdates;
                if (!fields.ContainsKey(nameof(FollowPlmUpdates))) saved.FollowPlmUpdates = options.FollowPlmUpdates;
                if (!fields.ContainsKey(nameof(UpdateServerUrl))) saved.UpdateServerUrl = options.UpdateServerUrl;
                if (!fields.ContainsKey(nameof(AdvertisedIp))) saved.AdvertisedIp = options.AdvertisedIp;
                saved.UpdateCheckMinutes = options.UpdateCheckMinutes;
                saved.TransferIdleSeconds = options.TransferIdleSeconds;
                saved.WorkerIdleMinutes = options.WorkerIdleMinutes;
                saved.MaxWorkerMemoryMb = options.MaxWorkerMemoryMb;
                if (!saved.CustomCachePolicy) saved.CopyCachePolicy(options);
                saved.StallWarningMinutes = options.StallWarningMinutes;
                saved.OfflineWarningSeconds = options.OfflineWarningSeconds;
                saved.FailureWarningCount = options.FailureWarningCount;
                saved.WorkerPath = options.WorkerPath;
                saved.WorkerArguments = options.WorkerArguments;
                saved.MaxRequestBytes = options.MaxRequestBytes;
                saved.BindAddress = options.BindAddress;
                saved.Token = string.IsNullOrEmpty(saved.Token) ? options.Token : Unprotect(saved.Token);
                options = saved;
            }
        }
        if (string.IsNullOrWhiteSpace(options.ServerUrl))
        {
            var setup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UPLM", "preview-agent-setup.json");
            if (File.Exists(setup))
            {
                var values = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(setup, Encoding.UTF8));
                if (values.TryGetValue("ServerUrl", out var server)) options.ServerUrl = Convert.ToString(server);
            }
        }
        if (overrides.TryGetValue("name", out var name) && !string.IsNullOrWhiteSpace(name)) options.Name = name.Trim();
        if (overrides.TryGetValue("port", out var portText) && int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port > 0)
            options.Port = port;
        if (overrides.TryGetValue("token", out var token)) options.Token = token;
        if (overrides.TryGetValue("worker", out var worker)) options.WorkerPath = worker;
        if (overrides.TryGetValue("workroot", out var workRoot)) options.WorkRoot = workRoot;
        if (overrides.TryGetValue("bind", out var bind)) options.BindAddress = bind;
        if (overrides.TryGetValue("timeout", out var timeoutText) && int.TryParse(timeoutText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout) && timeout > 0)
            options.TimeoutMinutes = timeout;
        if (overrides.ContainsKey("tray")) options.ShowMainWindow = false;

        if (string.IsNullOrWhiteSpace(options.BindAddress)) options.BindAddress = "0.0.0.0";
        options.NormalizeCachePolicy();
        Directory.CreateDirectory(options.WorkRoot);
        if (options.ServerUrl.Contains("#") && TryEnrollment(options.ServerUrl, out var origin, out var company))
        {
            options.ServerUrl = origin;
            options.EnrollmentCompany = company;
        }
        return options;
    }

    private void CopyCachePolicy(AgentOptions source)
    {
        OrphanHours = source.OrphanHours;
        FailureDays = source.FailureDays;
        ResultRetentionMinutes = source.ResultRetentionMinutes;
        BackupCount = source.BackupCount;
        CleanupMinutes = source.CleanupMinutes;
        CacheLimitGb = source.CacheLimitGb;
        CleanupFreeSpaceMb = source.CleanupFreeSpaceMb;
        WarningFreeSpaceMb = source.WarningFreeSpaceMb;
        MinimumFreeSpaceMb = source.MinimumFreeSpaceMb;
    }

    private void NormalizeCachePolicy()
    {
        OrphanHours = Math.Max(1, Math.Min(8760, OrphanHours));
        FailureDays = Math.Max(1, Math.Min(3650, FailureDays));
        ResultRetentionMinutes = Math.Max(1, Math.Min(525600, ResultRetentionMinutes));
        BackupCount = Math.Max(2, Math.Min(100, BackupCount));
        CleanupMinutes = Math.Max(1, Math.Min(1440, CleanupMinutes));
        CacheLimitGb = Math.Max(1, Math.Min(1048576, CacheLimitGb));
        MinimumFreeSpaceMb = Math.Max(0, MinimumFreeSpaceMb);
        WarningFreeSpaceMb = Math.Max(MinimumFreeSpaceMb, WarningFreeSpaceMb);
        CleanupFreeSpaceMb = Math.Max(1, Math.Max(WarningFreeSpaceMb, CleanupFreeSpaceMb));
        HistoryRetentionDays = Math.Max(1, Math.Min(3650, HistoryRetentionDays));
    }

    public AgentOptions Copy()
    {
        var copy = new JavaScriptSerializer().Deserialize<AgentOptions>(new JavaScriptSerializer().Serialize(this));
        copy.DataDirectory = DataDirectory;
        return copy;
    }

    public void Save()
    {
        var saved = Copy();
        saved.Token = "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(Token ?? ""), null, DataProtectionScope.CurrentUser));
        Directory.CreateDirectory(DataDirectory);
        var path = Path.Combine(DataDirectory, "settings.json");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(saved), new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
    }

    private static string Unprotect(string value) => !value.StartsWith("dpapi:", StringComparison.Ordinal) ? value
        : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value.Substring(6)), null, DataProtectionScope.CurrentUser));

    private static Dictionary<string, string> ParseArguments(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (args == null) return result;
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal)) continue;
            var name = argument.Substring(2);
            var separator = name.IndexOf('=');
            if (separator >= 0)
            {
                result[name.Substring(0, separator)] = name.Substring(separator + 1);
                continue;
            }
            if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
                result[name] = args[++index];
            else result[name] = "true";
        }
        return result;
    }
}
