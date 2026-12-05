using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TokenGauge;

/// <summary>
/// Installs Orbit for the current user, without admin rights: copies the program to
/// %LOCALAPPDATA%\Programs\Orbit, adds a Start menu shortcut and an entry in
/// "Aplicativos instalados" (with Uninstall). Settings and secrets stay in %APPDATA%\Orbit.
/// </summary>
public static class Installer
{
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Orbit";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Orbit");

    public static string InstalledExe => Path.Combine(InstallDir, "Orbit.exe");

    static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Orbit.lnk");

    /// <summary>This copy runs from the install folder.</summary>
    public static bool IsRunningInstalled =>
        Environment.ProcessPath is { } p &&
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(p)), Path.GetFullPath(InstallDir), StringComparison.OrdinalIgnoreCase);

    public static bool IsInstalled => File.Exists(InstalledExe);

    /// <summary>Libraries the framework-dependent build ships next to Orbit.dll (Windows APIs for Bluetooth).</summary>
    static readonly string[] Libraries = { "WinRT.Runtime.dll", "Microsoft.Windows.SDK.NET.dll" };

    /// <summary>The program's own files next to the running exe: just Orbit.exe for the single-file build,
    /// Orbit.* (exe, dll, deps, runtimeconfig) plus its libraries for the framework-dependent one.
    /// Never the whole folder (it may be Downloads).</summary>
    static string[] OwnFiles()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Caminho do programa desconhecido");
        var dir = Path.GetDirectoryName(exe)!;
        return Directory.GetFiles(dir, "Orbit.*")
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".exe" or ".dll" or ".json" or ".pdb")
            .Concat(Libraries.Select(l => Path.Combine(dir, l)).Where(File.Exists))
            .ToArray();
    }

    /// <summary>Copies the program, creates the shortcut and the uninstall entry. Returns the installed exe.</summary>
    public static string Install()
    {
        Directory.CreateDirectory(InstallDir);
        foreach (var f in OwnFiles())
            File.Copy(f, Path.Combine(InstallDir, Path.GetFileName(f)), overwrite: true);

        CreateShortcut(ShortcutPath, InstalledExe);
        Notify.ToastSink.Reset();

        using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            var version = typeof(Installer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
            k.SetValue("DisplayName", "Orbit");
            k.SetValue("DisplayVersion", version);
            k.SetValue("Publisher", "Orbit");
            k.SetValue("DisplayIcon", InstalledExe);
            k.SetValue("InstallLocation", InstallDir);
            k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
            k.SetValue("QuietUninstallString", $"\"{InstalledExe}\" --uninstall --quiet");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            long kb = Directory.GetFiles(InstallDir).Sum(f => new FileInfo(f).Length) / 1024;
            k.SetValue("EstimatedSize", (int)Math.Min(kb, int.MaxValue), RegistryValueKind.DWord);
        }

        // "Iniciar com o Windows" follows the installed copy
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            if (run?.GetValue("Orbit") is string) run.SetValue("Orbit", $"\"{InstalledExe}\"");

        return InstalledExe;
    }

    /// <summary>Removes the shortcut, the entries and (after this process exits) the program folder.
    /// Settings in %APPDATA%\Orbit are removed only when asked.</summary>
    public static void Uninstall(bool removeSettings)
    {
        try { File.Delete(ShortcutPath); } catch { }
        Notify.ToastSink.Unregister();
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); } catch { }
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            run?.DeleteValue("Orbit", throwOnMissingValue: false);
        }
        catch { }

        var targets = new System.Collections.Generic.List<string>();
        if (Directory.Exists(InstallDir)) targets.Add(InstallDir);
        if (removeSettings && Directory.Exists(Config.AppConfig.Dir)) targets.Add(Config.AppConfig.Dir);
        if (targets.Count == 0) return;

        // The running exe can't delete itself: a hidden cmd waits for this process to exit, then removes the folders.
        var rm = string.Join(" & ", targets.Select(t => $"rmdir /s /q \"{t}\""));
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 3 /nobreak >nul & {rm}")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }

    /// <summary>Starts the installed copy once this process has exited (it waits on our pid before taking the single-instance lock).</summary>
    public static void LaunchInstalled() =>
        Process.Start(new ProcessStartInfo(InstalledExe, $"--wait-pid {Environment.ProcessId}") { UseShellExecute = false });

    // ── .lnk without extra packages: IShellLinkW + IPersistFile ──

    static void CreateShortcut(string lnk, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lnk)!);
        var link = (IShellLinkW)(object)new ShellLink();
        link.SetPath(target);
        link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
        link.SetIconLocation(target, 0);
        link.SetDescription("Orbit: limites de IA, baterias, casa e agenda na borda da tela");
        ((IPersistFile)link).Save(lnk, true);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    sealed class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
