using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Upton.Pdm.PreviewAgent.Setup;

internal sealed class WindowsIntegration
{
    internal const string Agent = "Upton.Pdm.PreviewAgent.exe";
    internal const string Manager = "UplmPreviewAgentSetup.exe";
    internal const string Product = "UPLM 转图代理";
    internal const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\UPLM.PreviewAgent";
    private readonly string directory, desktop, menu, keyName;
    private readonly RegistryKey hive;

    internal WindowsIntegration(string directory) : this(directory,
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Registry.LocalMachine, UninstallKey) { }

    // 隔离测试使用独立的目录和注册表子键，正式入口始终使用本机公共目录。
    internal WindowsIntegration(string directory, string desktop, string programs, RegistryKey hive, string keyName)
    {
        if (string.IsNullOrWhiteSpace(desktop) || string.IsNullOrWhiteSpace(programs))
            throw new InvalidOperationException("无法获取 Windows 桌面或开始菜单目录。");
        this.directory = directory;
        this.desktop = desktop;
        menu = Path.Combine(programs, Product);
        this.hive = hive;
        this.keyName = keyName;
    }

    internal string RegisteredDirectory
    {
        get { using var key = hive.OpenSubKey(keyName); return key?.GetValue("InstallLocation") as string; }
    }

    internal static bool Same(string first, string second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        string.Equals(Path.GetFullPath(first).TrimEnd('\\'), Path.GetFullPath(second).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    internal void ValidateOwner()
    {
        var installed = RegisteredDirectory;
        if (!string.IsNullOrEmpty(installed) && !Same(installed, directory))
            throw new InvalidOperationException("本机已有转图代理，请选择已登记的安装目录，或卸载后再更换目录。");
    }

    internal void Register()
    {
        ValidateOwner();
        var agent = Path.Combine(directory, Agent);
        var manager = Path.Combine(directory, Manager);
        var source = Assembly.GetExecutingAssembly().Location;
        if (!Same(source, manager))
        {
            var temp = manager + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, temp);
                if (File.Exists(manager)) File.Replace(temp, manager, null);
                else File.Move(temp, manager);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        using (var key = hive.CreateSubKey(keyName))
        {
            key.SetValue("DisplayName", Product);
            key.SetValue("DisplayVersion", FileVersionInfo.GetVersionInfo(agent).FileVersion);
            key.SetValue("Publisher", "UPLM");
            key.SetValue("InstallLocation", directory);
            key.SetValue("DisplayIcon", "\"" + agent + "\",0");
            key.SetValue("UninstallString", "\"" + manager + "\" --uninstall");
            key.SetValue("QuietUninstallString", "\"" + manager + "\" --uninstall --silent");
            key.SetValue("ModifyPath", "\"" + manager + "\" --repair");
            key.SetValue("NoModify", 0, RegistryValueKind.DWord);
        }
        Shortcuts(true);
    }

    internal void Remove()
    {
        ValidateOwner();
        Shortcuts(false);
        if (Same(RegisteredDirectory, directory)) hive.DeleteSubKey(keyName, false);
        if (Directory.Exists(menu) && !Directory.EnumerateFileSystemEntries(menu).Any()) Directory.Delete(menu);
    }

    private void Shortcuts(bool create)
    {
        if (Directory.Exists(menu) && (File.GetAttributes(menu) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("开始菜单中的转图代理文件夹是目录链接，请先核对目录。");
        if (create) { Directory.CreateDirectory(desktop); Directory.CreateDirectory(menu); }
        var type = Type.GetTypeFromProgID("WScript.Shell", true);
        dynamic shell = Activator.CreateInstance(type);
        try
        {
            Link(desktop, Product, Agent, "--show");
            Link(menu, Product, Agent, "--show");
            Link(menu, "修复 " + Product, Manager, "--repair");
            Link(menu, "卸载 " + Product, Manager, "--uninstall");
        }
        finally { Marshal.FinalReleaseComObject(shell); }

        void Link(string folder, string title, string file, string arguments)
        {
            var path = Path.Combine(folder, title + ".lnk");
            var target = Path.Combine(directory, file);
            var exists = File.Exists(path);
            if (!create && !exists) return;
            if (exists && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("快捷方式为文件链接，请先核对桌面和开始菜单。");
            dynamic shortcut = shell.CreateShortcut(path);
            try
            {
                if (exists && !Same((string)shortcut.TargetPath, target))
                {
                    if (!create) return;
                    throw new InvalidOperationException("存在指向其他程序的同名快捷方式，请先改名后再修复。");
                }
                if (!create) { File.Delete(path); return; }
                shortcut.TargetPath = target;
                shortcut.Arguments = arguments;
                shortcut.Description = title;
                shortcut.WorkingDirectory = directory;
                shortcut.IconLocation = target + ",0";
                shortcut.Save();
                if (!File.Exists(path)) throw new IOException("快捷方式创建失败。");
            }
            finally { Marshal.FinalReleaseComObject(shortcut); }
        }
    }
}
