#nullable enable
using System;
using System.Net.Http.Headers;

namespace Upton.Pdm.Protocol;

public static class PlmHttpContract
{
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
