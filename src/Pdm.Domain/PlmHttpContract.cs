#nullable enable
using System;
using System.Net.Http.Headers;

namespace Upton.Pdm.Protocol;

// 只传主机级数值，统计不包含项目、图纸、人员、路径或诊断文本。
public sealed class PreviewHostMetrics
{
    public int Batches { get; set; }
    public int Succeeded { get; set; }
    public int Failed { get; set; }
    public int NotReturned { get; set; }
    public int ConsecutiveFailures { get; set; }
    public double MeanSeconds { get; set; }
    public double P95Seconds { get; set; }
    public long? FreeMb { get; set; }
    public bool DiskLow { get; set; }
    public bool DiskBlocked { get; set; }
    public bool StartupIssue { get; set; }
    public bool Stalled { get; set; }
    public PreviewHostMetrics Copy() => (PreviewHostMetrics)MemberwiseClone();
}

public static class PlmHttpContract
{
    public static bool IsPreviewLanAddress(System.Net.IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || b[0] == 172 && b[1] >= 16 && b[1] <= 31 || b[0] == 192 && b[1] == 168);
    }

    public const string MonitorNonce = "X-UPLM-Monitor-Nonce";
    public const string MonitorAuth = "X-UPLM-Monitor-Auth";

    public static string MonitorSignature(string token, string agentId, string nonce, string? body = null)
    {
        using var mac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(token));
        var data = "UPLM-MONITOR-V1\n" + agentId + "\n" + nonce + "\n" + (body == null ? "request" : "response\n" + body);
        return Convert.ToBase64String(mac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(data)));
    }

    public static bool MonitorRequestValid(string token, string agentId, string? nonce, string? signature, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(agentId) ||
            nonce == null || nonce.Length != 43 || nonce[10] != '.' || signature == null || signature.Length != 44 ||
            !long.TryParse(nonce.Substring(0, 10), out var seconds) || Math.Abs(now.ToUnixTimeSeconds() - seconds) > 90 ||
            !Guid.TryParseExact(nonce.Substring(11), "N", out _)) return false;
        var expected = MonitorSignature(token, agentId, nonce);
        var diff = 0;
        for (var i = 0; i < expected.Length; ++i) diff |= expected[i] ^ signature[i];
        return diff == 0;
    }

    public static string EnrollmentProof(string token, string agentId, string address, string name, int minutes, string? company, string attempt)
    {
        using var mac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(token));
        return Convert.ToBase64String(mac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(string.Join("\n",
            "UPLM-ENROLL-V1", agentId, address, name, minutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            company ?? "", attempt))));
    }

    public const string AgentChallenge = "X-UPLM-Agent-Challenge";

    public static string PreviewProof(string token, string nonce, string agentId, string address)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(token));
        return Convert.ToBase64String(hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(
            "UPLM-PREVIEW-ADDRESS-V1\n" + nonce + "\n" + agentId + "\n" + address)));
    }

    public const string RequestIdHeader = "X-PLM-Request-ID";
    public const string LegacyRequestIdHeader = "X-PDM-Request-ID";
    public const string AgentTokenHeader = "X-Plm-Agent-Token";
    public const string LegacyAgentTokenHeader = "X-Pdm-Agent-Token";
    public const string DocumentViewHeader = "X-PLM-Document-View";
    public const string LegacyDocumentViewHeader = "X-PDM-Document-View";
    public const string FolderIdHeader = "X-PLM-Folder-ID";
    public const string LegacyFolderIdHeader = "X-PDM-Folder-ID";
    public const string NameplateViewHeader = "X-PLM-Nameplate-View";
    public const string LegacyNameplateViewHeader = "X-PDM-Nameplate-View";
    public const string PreviewVersionHeader = "X-Plm-Preview-Version";
    public const string LegacyPreviewVersionHeader = "X-Pdm-Preview-Version";
    public const string PreviewSha256Header = "X-Plm-Preview-Sha256";
    public const string LegacyPreviewSha256Header = "X-Pdm-Preview-Sha256";
    public const string ApiService = "upton-plm-api";
    public const string UiHost = "appassets.plm.local";
    public const string LegacyUiHost = "appassets.pdm.local";
    public const string ClientVersionEvent = "plm-client-version";
    public const string LegacyClientVersionEvent = "pdm-client-version";
    public const string SessionStorageKey = "upton-plm-session";
    public const string LegacySessionStorageKey = "upton-pdm-session";

    public static string? ReadAgentToken(string? current, string? legacy)
    {
        if (current == null) return legacy;
        if (legacy == null || string.Equals(current, legacy, StringComparison.Ordinal)) return current;
        return null;
    }

    public static void AddAgentToken(HttpRequestHeaders headers, string credential)
    {
        // The same request works with an agent or API upgraded on either side.
        headers.Add(AgentTokenHeader, credential);
        headers.Add(LegacyAgentTokenHeader, credential);
    }
}
