using System;
using System.Reflection;
using Microsoft.Win32;

namespace Upton.Pdm.Desktop;

internal static class DesktopStartupSettings
{
    private const string PreferenceKeyPath = @"Software\UPTON\PLM Desktop";
    private const string LegacyPreferenceKeyPath = @"Software\UPTON\PDM Desktop";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string PreferenceName = "StartWithWindows";
    private const string RunValueName = "UPLM";
    private const string PreviousRunValueName = "UPTON PLM";
    private const string LegacyRunValueName = "UPTON PDM";

    public static bool EnsureConfigured()
    {
        using var preferenceKey = Registry.CurrentUser.CreateSubKey(PreferenceKeyPath);
        var configured = preferenceKey?.GetValue(PreferenceName);
        if (configured == null)
        {
            using var legacyKey = Registry.CurrentUser.OpenSubKey(LegacyPreferenceKeyPath);
            configured = legacyKey?.GetValue(PreferenceName) ?? 1;
            preferenceKey?.SetValue(PreferenceName, Convert.ToInt32(configured), RegistryValueKind.DWord);
        }

        var enabled = Convert.ToInt32(configured) != 0;
        ApplyRunEntry(enabled);
        return enabled;
    }

    public static void SetEnabled(bool enabled)
    {
        using (var preferenceKey = Registry.CurrentUser.CreateSubKey(PreferenceKeyPath))
        {
            preferenceKey?.SetValue(PreferenceName, enabled ? 1 : 0, RegistryValueKind.DWord);
        }

        ApplyRunEntry(enabled);
    }

    private static void ApplyRunEntry(bool enabled)
    {
        using var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (enabled)
        {
            var executable = Assembly.GetEntryAssembly()?.Location
                ?? throw new InvalidOperationException("无法确定PLM客户端程序路径。");
            runKey?.SetValue(RunValueName, string.Concat('"', executable, '"', " --startup"), RegistryValueKind.String);
            runKey?.DeleteValue(PreviousRunValueName, false);
            runKey?.DeleteValue(LegacyRunValueName, false);
        }
        else
        {
            runKey?.DeleteValue(RunValueName, false);
            runKey?.DeleteValue(PreviousRunValueName, false);
            runKey?.DeleteValue(LegacyRunValueName, false);
        }
    }
}
