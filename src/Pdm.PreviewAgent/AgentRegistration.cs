using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Upton.Pdm.Protocol;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Upton.Pdm.PreviewAgent;

internal static partial class Program
{
    private static volatile AgentOptions approved;
    private static long validUntil;
    internal static AgentOptions ApprovedOptions
    {
        set
        {
            System.Threading.Interlocked.Exchange(ref validUntil, DateTime.UtcNow.AddMinutes(3).Ticks);
            approved = value;
        }
    }
    internal static bool CanReceive(AgentOptions options) => !options.RequireApproval ||
        (approved == options && DateTime.UtcNow.Ticks < System.Threading.Interlocked.Read(ref validUntil) && !string.IsNullOrWhiteSpace(options.Token));
}

internal sealed class AgentRegistration
{
    public string State { get; set; }
    public string Attempt { get; set; }
    public string Company { get; set; }
    public string Plm { get; set; }
    public string Address { get; set; }
    public string HostId { get; set; }
    public bool Disabled { get; set; }

    internal static string[] LocalIps(AgentOptions options)
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && Upton.Pdm.Protocol.PlmHttpContract.IsPreviewLanAddress(a))
            .Select(a => a.ToString()).Where(ip => options.BindAddress == "0.0.0.0" || options.BindAddress == ip)
            .Distinct().OrderBy(ip => ip).ToArray();
    }

    internal static string PickIp(string[] available, string manual, string plm)
    {
        if (!string.IsNullOrWhiteSpace(manual)) return available.Contains(manual) ? manual : null;
        if (available.Length == 1) return available[0];
        if (!Uri.TryCreate(plm, UriKind.Absolute, out var target) || !IPAddress.TryParse(target.Host, out var remote)
            || remote.AddressFamily != AddressFamily.InterNetwork) return null;
        // 多网卡只选系统到 PLM 的实际出口，不发送数据报。
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(remote, target.Port);
        var route = ((IPEndPoint)socket.LocalEndPoint).Address.ToString();
        return available.Contains(route) ? route : null;
    }

    internal static AgentRegistration Read(AgentOptions options)
    {
        var path = Path.Combine(options.DataDirectory, "registration.json");
        if (!File.Exists(path)) return null;
        var result = new JavaScriptSerializer().Deserialize<AgentRegistration>(File.ReadAllText(path));
        return result?.Plm == options.ServerUrl && result.HostId == Program.HostId && result.Company == options.EnrollmentCompany ? result : null;
    }

    internal void Write(AgentOptions options)
    {
        var path = Path.Combine(options.DataDirectory, "registration.json");
        File.WriteAllText(path + ".tmp", new JavaScriptSerializer().Serialize(this), new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(path + ".tmp", path, null); else File.Move(path + ".tmp", path);
    }
}

internal sealed partial class AgentMainForm
{
    private DateTime nextSync;
    private AgentOptions syncingOptions;
    private bool syncing;

    private sealed class SyncReply
    {
        public string State { get; set; }
        public string Modulus { get; set; }
        public string Exponent { get; set; }
    }

    private static readonly HttpClient EnrollmentClient = new HttpClient(PlmTransport.Create(false)) { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 4096 };

    private static async Task<SyncReply> RequestAsync(AgentOptions options, string url, string attempt, string envelope = null)
    {
        var proof = PlmHttpContract.EnrollmentProof(options.Token, Program.HostId, url, options.Name,
            options.TimeoutMinutes, options.EnrollmentCompany, attempt);
        var serializer = new JavaScriptSerializer();
        using var body = new StringContent(serializer.Serialize(new {
            agentId = Program.HostId, name = options.Name, agentUrl = url, timeoutMinutes = options.TimeoutMinutes,
            company = options.EnrollmentCompany, attempt, proof, envelope
        }), Encoding.UTF8, "application/json");
        using var response = await EnrollmentClient.PostAsync(options.ServerUrl.TrimEnd('/') + "/api/system-settings/preview-servers/enroll", body);
        response.EnsureSuccessStatusCode();
        return serializer.Deserialize<SyncReply>(await response.Content.ReadAsStringAsync());
    }

    private async Task RegisterAsync(bool manual)
    {
        var options = Program.Options;
        if (syncing || IsDisposed || !manual && syncingOptions == options && DateTime.UtcNow < nextSync) return;
        if (Program.SettingsPending || Program.ExitRequested || !Program.Listening) return;
        syncingOptions = options;
        nextSync = DateTime.UtcNow.AddSeconds(20);
        if (!AgentOptions.TryAddress(options.ServerUrl, out _))
        { registration.Text = "请将 PLM「图纸转换」中的本公司接入地址粘贴到上方并保存。"; return; }
        if (string.IsNullOrWhiteSpace(options.Token))
        { registration.Text = "原配置缺少主机令牌，请核对原登记。"; return; }
        syncing = true;
        try
        {
            var last = AgentRegistration.Read(options);
            if (!manual && (last?.State == "rejected" || last?.State == "removed"))
            {
                registration.Text = last.State == "removed" ? "已移除，如需恢复请重新申请。" : "申请已驳回，核对后可重新申请。";
                return;
            }
            var ip = await Task.Run(() => AgentRegistration.PickIp(AgentRegistration.LocalIps(options), options.AdvertisedIp, options.ServerUrl));
            if (options != Program.Options || IsDisposed) return;
            if (ip == null) { registration.Text = "请在本机 IP 中选择可用的局域网网卡。"; return; }
            var url = new Uri("http://" + ip + ":" + options.Port).GetLeftPart(UriPartial.Authority);
            var attempt = !manual && last?.Attempt != null ? last.Attempt : Guid.NewGuid().ToString("N");
            var reply = await RequestAsync(options, url, attempt);
            if (options != Program.Options || IsDisposed) return;
            if (reply.State == "key")
            {
                if (!manual && (last?.State == "approved" || last?.State == "disabled" || last?.Address != null && last.State == null))
                    reply.State = "removed";
                else if (options.Token.Length < 32)
                { registration.Text = "旧令牌过短，请在 PLM 核对原登记。"; return; }
                else
                {
                    using var rsa = new RSACng();
                    rsa.ImportParameters(new RSAParameters { Modulus = Convert.FromBase64String(reply.Modulus), Exponent = Convert.FromBase64String(reply.Exponent) });
                    if (rsa.KeySize != 3072) throw new InvalidDataException();
                    var envelope = Convert.ToBase64String(rsa.Encrypt(Encoding.UTF8.GetBytes(options.Token), RSAEncryptionPadding.OaepSHA256));
                    reply = await RequestAsync(options, url, attempt, envelope);
                }
            }
            if (options != Program.Options || IsDisposed) return;
            var state = reply.State;
            var label = state switch
            {
                "approved" => "已批准 · " + url,
                "disabled" => "PLM 已停用本机",
                "rejected" => "申请已驳回，核对后可重新申请。",
                "removed" => "已移除，如需恢复请重新申请。",
                "pending" => "待 PLM 审批 · " + Program.HostId.Substring(0, 8),
                "company" => "未提交申请。请在上方粘贴含 # 的本公司接入地址并保存。",
                "conflict" => "登记冲突，请核对原主机和地址。",
                _ => throw new InvalidDataException()
            };
            Program.ApprovedOptions = state == "approved" ? options : null;
            registration.Text = label;
            nextSync = DateTime.UtcNow.AddSeconds(state == "pending" ? 10 : 45);
            if (state == "company" || state == "conflict") return;
            if (last?.State != state || last.Address != url || last.Attempt != attempt)
            {
                new AgentRegistration { Plm = options.ServerUrl, Company = options.EnrollmentCompany, Address = url,
                    HostId = Program.HostId, Disabled = state == "disabled", State = state, Attempt = attempt }.Write(options);
                Program.Journal.Log("信息", label);
            }
        }
        catch (Exception error)
        {
            nextSync = DateTime.UtcNow.AddSeconds(30);
            Program.Journal.Diagnostic(error.ToString());
            if (!IsDisposed) registration.Text = "接入状态未确认，请核对网络和 PLM 版本，稍后自动重试。";
        }
        finally { syncing = false; }
    }
}
