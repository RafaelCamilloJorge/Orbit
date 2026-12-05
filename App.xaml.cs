using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using TokenGauge.Config;

namespace TokenGauge;

public sealed record AppOptions(bool Demo, string? SnapshotPath, bool Expanded, bool Connect, bool ConnectApple = false, string? SettingsPage = null, bool AutoHide = false)
{
    /// <summary>With --snapshot: renders the "Adicionar IA" window.</summary>
    public bool AddAi { get; init; }
    /// <summary>--layout X / --mono / --dense: overrides the look for this run only (testing, previews).</summary>
    public string? Layout { get; init; }
    public bool Mono { get; init; }
    public bool Dense { get; init; }
    /// <summary>--install / --uninstall [--quiet] / --wait-pid N (used after installing).</summary>
    public bool Install { get; init; }
    public bool Uninstall { get; init; }
    public bool Quiet { get; init; }
    public int WaitPid { get; init; }
    public string? Lang { get; init; }

    public static AppOptions Parse(string[] args)
    {
        bool demo = false, expanded = false, connect = false, connectApple = false, autoHide = false, addAi = false;
        string? snapshot = null, settings = null, layout = null;
        bool mono = false, dense = false, install = false, uninstall = false, quiet = false;
        int waitPid = 0;
        string? lang = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--demo": demo = true; break;
                case "--autohide": autoHide = true; break; // turns "esconder na borda" on for this run only (testing)
                case "--expanded": expanded = true; break;
                case "--connect": connect = true; break; // with --snapshot: renders the connection window
                case "--add-ai": addAi = true; break; // with --snapshot: renders "Adicionar IA"
                case "--connect-apple": connectApple = true; break; // with --snapshot: renders the Apple window
                case "--layout" when i + 1 < args.Length: layout = args[++i].ToLowerInvariant(); break;
                case "--mono": mono = true; break;
                case "--install": install = true; break;
                case "--lang" when i + 1 < args.Length: lang = args[++i]; break;
                case "--uninstall": uninstall = true; break;
                case "--quiet": quiet = true; break;
                case "--wait-pid" when i + 1 < args.Length: int.TryParse(args[++i], out waitPid); break;
                case "--dense": dense = true; break;
                case "--snapshot" when i + 1 < args.Length: snapshot = args[++i]; break;
                case "--settings": settings = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : ""; break; // opens the settings screen (optionally on a page)
            }
        }
        return new AppOptions(demo, snapshot, expanded, connect, connectApple, settings, autoHide) { AddAi = addAi, Layout = layout, Mono = mono, Dense = dense, Install = install, Uninstall = uninstall, Quiet = quiet, WaitPid = waitPid, Lang = lang };
    }
}

public partial class App : Application
{
    public const string Name = "Orbit";

    Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var opts = AppOptions.Parse(e.Args);

        if (opts.Uninstall) { RunUninstall(opts.Quiet); Shutdown(); return; }
        if (e.Args.Length == 2 && e.Args[0] == "--notify-test") { NotifyTest(e.Args[1]); return; }
        if (opts.Install) { RunInstall(); Shutdown(); return; }
        if (opts.WaitPid > 0)
        {
            // started by the installer: let the old copy close first
            try { Process.GetProcessById(opts.WaitPid).WaitForExit(15000); } catch { /* already gone */ }
        }

        AppConfig.MigrateFromOldName();
        Loc.Init(AppConfig.FilePath);
        if (opts.Lang != null) Loc.Set(opts.Lang);
        TokenGauge.Providers.ForecastSettings.DemoOnly = opts.Demo;

        if (opts.SnapshotPath == null)
        {
            _mutex = new Mutex(true, @"Local\Orbit.Widget", out bool created);
            if (!created) { Shutdown(); return; }
        }

        Apple.ICloudClient.Log = msg => LogError(new Exception(msg));

        DispatcherUnhandledException += (_, ev) =>
        {
            ev.Handled = true;
            LogError(ev.Exception);
        };

        new MainWindow(opts).Show();
    }

    /// <summary>--notify-test file: shows one notice, then writes what Windows did with it (for testing).</summary>
    void NotifyTest(string outFile)
    {
        var sink = new Notify.ToastSink(_ => { });
        bool ok = sink.TryInit();
        sink.Show(new Notify.Notice("Avisos do Orbit funcionando", "É assim que eles aparecem.", Notify.NotifyLevel.Info, "open"));
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            string result;
            try
            {
                var n = global::Windows.UI.Notifications.ToastNotificationManager.History.GetHistory(Notify.ToastSink.AppId).Count;
                result = $"init={ok} status='{Notify.ToastSink.Status()}' history={n}";
            }
            catch (Exception ex) { result = $"init={ok} erro={ex.Message}"; }
            System.IO.File.WriteAllText(outFile, result);
            Shutdown();
        };
        t.Start();
    }

    /// <summary>Installs this copy for the current user and starts the installed one.</summary>
    internal static bool RunInstall(bool quiet = false)
    {
        try
        {
            if (!Installer.IsRunningInstalled) Installer.Install();
            Installer.LaunchInstalled();
            return true;
        }
        catch (Exception ex)
        {
            LogError(ex);
            if (!quiet) MessageBox.Show("Não consegui instalar o Orbit: " + ex.Message, Name, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    static void RunUninstall(bool quiet)
    {
        if (!quiet && MessageBox.Show("Desinstalar o Orbit deste PC?", Name, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        bool removeSettings = !quiet && MessageBox.Show(
            "Apagar também as configurações e as conexões salvas (chaves, sessão da Apple, agendas)?\n\n" +
            "Escolha Não para manter, caso queira instalar de novo depois.",
            Name, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        // close the running widget first, or its files stay locked
        // only the installed copy: a copy running from another folder is left alone
        foreach (var p in Process.GetProcessesByName("Orbit"))
        {
            if (p.Id == Environment.ProcessId) continue;
            try
            {
                var path = p.MainModule?.FileName;
                if (path == null || !path.StartsWith(Installer.InstallDir, StringComparison.OrdinalIgnoreCase)) continue;
                p.Kill();
                p.WaitForExit(5000);
            }
            catch { /* not ours to close */ }
        }
        try { Installer.Uninstall(removeSettings); }
        catch (Exception ex) { LogError(ex); }
        if (!quiet) MessageBox.Show("O Orbit foi desinstalado.", Name, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    public static void LogError(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.AppendAllText(Path.Combine(AppConfig.Dir, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { /* nothing else to do */ }
    }
}
