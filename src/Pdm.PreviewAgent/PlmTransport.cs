using System;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Upton.Pdm.PreviewAgent;

internal static class PlmTransport
{
    private static readonly Lazy<X509Certificate2> Root = new Lazy<X509Certificate2>(() =>
    {
        using var stream = typeof(PlmTransport).Assembly.GetManifestResourceStream("UPLM.Preview.IntranetCA");
        using var reader = new System.IO.StreamReader(stream);
        return new X509Certificate2(Convert.FromBase64String(reader.ReadToEnd()));
    });

    internal static HttpClientHandler Create(bool useCookies = true) => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = useCookies,
        ServerCertificateCustomValidationCallback = Validate
    };

    internal static bool Validate(HttpRequestMessage request, X509Certificate2 leaf, X509Chain systemChain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        var uri = request?.RequestUri;
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors || leaf == null ||
            uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host != "192.168.2.8" || uri.Port != 5443 || uri.UserInfo.Length != 0 ||
            systemChain == null || systemChain.ChainStatus.Any(s =>
                (s.Status & ~(X509ChainStatusFlags.PartialChain | X509ChainStatusFlags.UntrustedRoot)) != 0))
            return false;

        // 仅补足本公司根证书。签发脚本限定根证书直接签发服务器证书。
        using var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        policy.ExtraStore.Add(Root.Value);
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        policy.RevocationMode = systemChain.ChainPolicy.RevocationMode;
        policy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        return chain.Build(leaf) && chain.ChainElements.Count == 2 &&
            chain.ChainElements[1].Certificate.RawData.SequenceEqual(Root.Value.RawData) &&
            chain.ChainStatus.All(s => s.Status == X509ChainStatusFlags.UntrustedRoot);
    }
}
