#requires -Version 7.5
# 使用空的自定义根列表模拟未安装公司根证书的电脑。仅访问 /health，不申请接入。
[CmdletBinding()]
param([Parameter(Mandatory)][string]$AgentPath,
      [Parameter(Mandatory)][string]$EnrollmentAddress)
$ErrorActionPreference='Stop'
$a=[Reflection.Assembly]::LoadFile((Resolve-Path -LiteralPath $AgentPath).Path)
$flags=[Reflection.BindingFlags]'NonPublic,Static'
$values=@($EnrollmentAddress,$null,$null)
if (!$a.GetType('Upton.Pdm.PreviewAgent.AgentOptions').GetMethod('TryEnrollment',$flags).Invoke($null,$values) -or !$values[2] -or ([uri]$values[1]).Scheme -ne 'https') {
    throw '请使用 PLM 复制的完整 HTTPS 公司接入地址。'
}
$url=[uri]($values[1]+'/health')
$handler=$a.GetType('Upton.Pdm.PreviewAgent.PlmTransport').GetMethod('Create',$flags).Invoke($null,@($false))
if ($handler.AllowAutoRedirect -or $handler.UseCookies) { throw '接入请求不允许重定向或携带 Cookie。' }
Add-Type -TypeDefinition @'
using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
public class UplmIntranetTlsProbe {
 public static SslPolicyErrors Errors;
 public static HttpClient Client(HttpClientHandler agent, Uri url) {
  var h=new SocketsHttpHandler{ AllowAutoRedirect=false,UseProxy=false };
  h.SslOptions.CertificateChainPolicy=new X509ChainPolicy {TrustMode=X509ChainTrustMode.CustomRootTrust,RevocationMode=X509RevocationMode.NoCheck};
  h.SslOptions.RemoteCertificateValidationCallback=(s,c,chain,errors)=>{
    Errors=errors;
    using var req=new HttpRequestMessage(HttpMethod.Get,url);
    var check = agent.ServerCertificateCustomValidationCallback;
    var leaf = (X509Certificate2)c;
    using var other = new HttpRequestMessage(HttpMethod.Get,new UriBuilder(url){Port=url.Port==443?444:443}.Uri);
    return !check(other,leaf,chain,errors)
        && !check(req,leaf,chain,errors | SslPolicyErrors.RemoteCertificateNameMismatch)
        && !check(req,null,chain,errors | SslPolicyErrors.RemoteCertificateNotAvailable)
        && check(req,leaf,chain,errors);
  };
  return new HttpClient(h);
 }
}
'@
$client=[UplmIntranetTlsProbe]::Client($handler,$url)
try{
 $clock=[Diagnostics.Stopwatch]::StartNew()
 $json=$client.GetStringAsync($url).GetAwaiter().GetResult()
 if(($json|ConvertFrom-Json).status -ne 'ok' -or [UplmIntranetTlsProbe]::Errors -ne 'RemoteCertificateChainErrors'){throw '隔离验证失败'}
 "通过空根列表握手及端口、名称、缺失证书拒绝测试 $([UplmIntranetTlsProbe]::Errors) $($clock.ElapsedMilliseconds)ms"
}finally{$client.Dispose();$handler.Dispose()}