using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Upton.Pdm.PreviewAgent;
using AgentProgram = Upton.Pdm.PreviewAgent.Program;

internal static partial class Program
{
    // 无需启动 CAD 或使用业务数据。每次在独立验收进程运行。
    public static async Task FleetChecks(string root)
    {
        directory = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        JournalChecks();
        var id = AgentProgram.LoadAgentId(directory);
        CacheChecks(id);
        var marker = Path.Combine(directory,"upgrade-test.attempted");
        var now = DateTime.UtcNow.AddMinutes(3);
        const string target = "1.5.3.0";
        Check(AgentProgram.RetryBlock(marker,target,false,now,out _) == null, "全新包允许首次切换");
        AgentProgram.WriteAttempt(marker,target,1,"pending");
        Check(AgentProgram.RetryBlock(marker,target,true,now,out _) != null, "切换结果未确认时禁止重入");
        AgentProgram.WriteAttempt(marker,target,1,"restored");
        Check(AgentProgram.RetryBlock(marker,target,false,DateTime.UtcNow,out _) != null, "回退后避免立即重启");
        Check(AgentProgram.RetryBlock(marker,target,false,now,out var count) == null && count == 1, "已恢复后允许一次自动重试");
        AgentProgram.WriteAttempt(marker,target,2,"restored");
        Check(AgentProgram.RetryBlock(marker,target,false,now,out _) != null && AgentProgram.RetryBlock(marker,target,true,now,out _) == null, "自动补试有上限，允许手动恢复");
        Check(AgentProgram.RetryBlock(marker,"1.5.4.0",true,now,out _) != null, "不同版本禁止复用回退记录");
        Check(id == AgentProgram.LoadAgentId(directory), "重启保留主机身份");
        var channel = new Uri("http://127.0.0.1/updates/preview-agent/");
        var offer = new { Version="99.0.0.0", Sha256=new string('0',64),
            Signature=Convert.ToBase64String(new byte[256]), ExpiresUtcTicks=DateTime.UtcNow.AddMinutes(30).Ticks };
        Check(AgentProgram.VerifyOffer(Json.Serialize(new {Version="1.0.0.0",offer.ExpiresUtcTicks}), id, channel) == null, "拒绝降级");
        Check(AgentProgram.VerifyOffer(Json.Serialize(new {offer.Version,ExpiresUtcTicks=1L}), id, channel) == null, "忽略已过期批次");
        try { AgentProgram.VerifyOffer(Json.Serialize(offer), id, channel); throw new Exception("无效签名被接受"); }
        catch (InvalidDataException) { Check(true, "拒绝无效更新签名"); }

        var options = new AgentOptions { DataDirectory=directory, WorkRoot=directory, WorkerPath=typeof(AgentProgram).Assembly.Location,
            BindAddress="127.0.0.1",Port=0,Token=Guid.NewGuid().ToString("N") };
        var dispatch = Guid.NewGuid();
        var file = Path.Combine(directory, "response.test");
        File.WriteAllText(file, "receipt");
        var saved = AgentProgram.RetainResult(options,dispatch,file);
        Set("Options", options);
        Set("Journal", new AgentJournal(Path.Combine(directory,"records"),30));
        typeof(AgentProgram).GetField("AgentId",PrivateStatic).SetValue(null,id);
        typeof(AgentProgram).GetMethod("StartServer",PrivateStatic).Invoke(null,new object[]{options});
        var listener = (TcpListener)typeof(AgentProgram).GetField("server",PrivateStatic).GetValue(null);
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy=false }) {
                BaseAddress=new Uri("http://" + listener.LocalEndpoint), Timeout=TimeSpan.FromSeconds(5) };
            Check(AgentOptions.TryAddress(" https://plm.example.invalid/path/ ",out var parsed) &&
                parsed=="https://plm.example.invalid/path" && !AgentOptions.TryAddress("http://user@host",out _) &&
                !AgentOptions.TryAddress("http://example.invalid?a=2",out _), "排除地址中的凭据或查询参数");
            var company = Guid.NewGuid().ToString();
            Check(AgentOptions.TryEnrollment("https://plm.example.invalid/#" + company, out var site, out var scope) &&
                scope == company && site == "https://plm.example.invalid" &&
                !AgentOptions.TryEnrollment("http://user@host#" + company, out _, out _) &&
                !AgentOptions.TryEnrollment("http://plm#unknown", out _, out _), "本公司地址与登录信息隔离");
            var applicant = new AgentOptions { RequireApproval = true, Token = "fixture" };
            Check(!Upton.Pdm.PreviewAgent.Program.CanReceive(applicant), "待审主机不得接单");
            Upton.Pdm.PreviewAgent.Program.ApprovedOptions = applicant;
            Check(Upton.Pdm.PreviewAgent.Program.CanReceive(applicant) &&
                !Upton.Pdm.PreviewAgent.Program.CanReceive(applicant.Copy()), "审批绑定当前配置，切换地址重新核验");
            Upton.Pdm.PreviewAgent.Program.ApprovedOptions = null;
            var addresses = new[]{"10.0.0.5","192.168.0.2"};
            Check(AgentRegistration.PickIp(addresses,"192.168.0.2","")==addresses[1] &&
                AgentRegistration.PickIp(addresses,"192.168.0.3","")==null &&
                AgentRegistration.PickIp(addresses,"","")==null &&
                AgentRegistration.PickIp(new[] {addresses[0]},"","")==addresses[0], "多网卡无歧义选择和失效网卡保护");
            var savedProfile=options.Copy();
            savedProfile.ServerUrl="http://plm.example.invalid";
            savedProfile.EnrollmentCompany=company;
            savedProfile.AutomaticUpdates=false;
            savedProfile.AdvertisedIp=addresses[0];
            savedProfile.FollowPlmUpdates=false;
            savedProfile.UpdateServerUrl="https://mirror.example.invalid";
            savedProfile.Save();
            var restored=AgentOptions.Load(new[] {"--dataroot",directory});
            Check(restored.EnrollmentAddress == savedProfile.ServerUrl + "#" + company &&
                restored.ServerUrl == savedProfile.ServerUrl && restored.EnrollmentCompany == company,
                "保存后重载保留完整本公司接入地址，服务连接不带公司片段");
            Check(!restored.AutomaticUpdates && restored.ChannelOrigin==savedProfile.UpdateServerUrl &&
                restored.Token==options.Token && restored.AdvertisedIp==addresses[0], "独立更新地址和手动选卡重启保持");
            restored.FollowPlmUpdates=true;
            Check(restored.ChannelOrigin==restored.ServerUrl,"跟随 PLM 时使用当前地址");
            new AgentRegistration { Plm=restored.ServerUrl,Company=company,Address="http://10.0.0.5:5199",HostId=id }.Write(restored);
            Check(AgentRegistration.Read(restored)?.HostId==id && AgentRegistration.Read(options)==null,"不同 PLM 地址不复用登记");
            var otherCompany = restored.Copy();
            otherCompany.EnrollmentCompany = Guid.NewGuid().ToString();
            Check(AgentRegistration.Read(otherCompany)==null, "同一 PLM 地址切换公司不复用登记");
            using var challenge=new HttpRequestMessage(HttpMethod.Get,"/identity");
            var nonce=Guid.NewGuid().ToString("N");
            challenge.Headers.Add(Upton.Pdm.Protocol.PlmHttpContract.AgentChallenge,nonce);
            using var verified=await client.SendAsync(challenge);
            Check(await verified.Content.ReadAsStringAsync()==Upton.Pdm.Protocol.PlmHttpContract.PreviewProof(options.Token,nonce,id,
                client.BaseAddress.GetLeftPart(UriPartial.Authority)), "回连挑战绑定实际地址和主机标识");
            await MonitorChecks(client,options,id);
            var result="/result/"+dispatch.ToString("N");
            Check((await client.GetAsync(result)).StatusCode==HttpStatusCode.Unauthorized,"匿名请求不能读取结果");
            client.DefaultRequestHeaders.Add("X-Pdm-Agent-Token",options.Token);
            client.DefaultRequestHeaders.Add("X-UPLM-Preview-Agent",Guid.NewGuid().ToString("N"));
            Check((await client.GetAsync(result)).StatusCode==HttpStatusCode.NotFound,"拒绝非原机结果");
            Check((await client.PostAsync("/convert", Request("测试.SLDPRT"))).StatusCode==HttpStatusCode.ServiceUnavailable,"拒绝错误主机派单");
            client.DefaultRequestHeaders.Remove("X-UPLM-Preview-Agent");
            client.DefaultRequestHeaders.Add("X-UPLM-Preview-Agent",id);
            Check(await client.GetStringAsync(result)=="receipt","回传中断可凭派单号取回");
            File.SetLastWriteTimeUtc(saved,DateTime.UtcNow.AddMinutes(-65));
            Check((await client.GetAsync(result)).StatusCode==HttpStatusCode.NotFound,"过期结果不可取回");
            options.MinimumFreeSpaceMb=int.MaxValue;
            Check((await client.PostAsync("/convert",Request("测试.SLDPRT"))).StatusCode==HttpStatusCode.ServiceUnavailable,"磁盘不足暂停接单");
            options.MinimumFreeSpaceMb=0;
            var updating=typeof(AgentProgram).GetField("Updating",PrivateStatic);
            updating.SetValue(null,true);
            Check(AgentProgram.InspectCache(options,true)==null,"升级中不启动缓存清理");
            Check((await client.PostAsync("/convert",Request("测试.SLDPRT"))).StatusCode==HttpStatusCode.ServiceUnavailable,"切换版本期间拒绝新派单");
            updating.SetValue(null,false);
            using var blocked = new TcpClient();
            await blocked.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var head=Encoding.ASCII.GetBytes("POST /convert HTTP/1.1\r\nX-Pdm-Agent-Token: "+options.Token+"\r\nContent-Length: 300\r\n\r\n");
            await blocked.GetStream().WriteAsync(head,0,head.Length);
            await WaitUntil(()=>AgentProgram.Busy);
            Check((await client.PostAsync("/convert",Request("测试.SLDPRT"))).StatusCode==HttpStatusCode.ServiceUnavailable
                && AgentProgram.Queued==0,"繁忙立即返回，不堆积队列");
            await WaitUntil(()=>AgentProgram.ActiveJob!=null && File.Exists(Path.Combine(AgentProgram.ActiveJob,"request.zip")));
            var activePath = AgentProgram.ActiveJob;
            var automatic=AgentProgram.InspectCache(options, true, true);
            Check(automatic != null && automatic.LastAutomatic != default && File.Exists(Path.Combine(activePath,"request.zip")),
                "自动清理期间保留正在接收的真实回环请求");
            var next=options.Copy();
            next.Name="等待设置生效";
            AgentProgram.QueueSettings(next);
            await AgentProgram.ApplyPendingSettingsAsync();
            Check(AgentProgram.Options==options && AgentProgram.SettingsPending, "任务中延后设置切换");
            blocked.Close();
            await WaitUntil(()=>!AgentProgram.Busy);
            Check((await client.GetStringAsync("/health")).Contains(id) && AgentProgram.Journal.TotalRequests==1, "中断后恢复接单且无重复批次");
            for(var retry=0;retry<50 && AgentProgram.SettingsPending;retry++)
            { await Task.Delay(20); await AgentProgram.ApplyPendingSettingsAsync(); }
            Check(AgentProgram.Options==next && !AgentProgram.SettingsPending, "任务结束后设置生效");
        }
        finally { listener.Stop(); }
    }
}
