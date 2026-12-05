using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
using WinForms = System.Windows.Forms;

namespace TokenGauge.Notify;

/// <summary>
/// Windows toasts for an app without a package. Windows only puts them on the screen (a banner) for an app id
/// it knows from a Start menu shortcut: an id registered only under HKCU\Software\Classes\AppUserModelId
/// goes silently to the notification center. So Orbit uses the id of its Start menu shortcut (the one the
/// installer creates) and falls back to the registered id when there is none.
/// Clicks work while Orbit is running (it always is). "Abrir" takes you to the thing; "Dispensar" just closes it.
/// </summary>
public sealed class ToastSink : INotificationSink
{
    const string RegisteredId = "Orbit.Widget";
    const string RegKey = @"Software\Classes\AppUserModelId\" + RegisteredId;

    static string? _shortcutId;
    static bool _looked;

    /// <summary>The app id toasts go out with: the Start menu shortcut's when there is one.</summary>
    public static string AppId => ShortcutAppId() ?? RegisteredId;

    /// <summary>False = no Start menu shortcut to this exe: notices land only in the notification center.</summary>
    public static bool HasShortcut => ShortcutAppId() != null;

    /// <summary>
    /// The app id Windows gave the Start menu shortcut that opens this exe (what Get-StartApps lists).
    /// Ids under a known folder look like "{guid}\Programs\Orbit\Orbit.exe"; others are the full path.
    /// </summary>
    static string? ShortcutAppId()
    {
        if (_looked) return _shortcutId;
        _looked = true;
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return null;
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return null;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic folder = shell.NameSpace("shell:AppsFolder");
            foreach (dynamic item in folder.Items())
            {
                string id = item.Path;
                if (ExpandAppId(id) is { } path && string.Equals(Path.GetFullPath(path), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
                    return _shortcutId = id;
            }
        }
        catch { /* no shell: the registered id */ }
        return null;
    }

    /// <summary>Forget the shortcut lookup (after installing, the shortcut changes).</summary>
    public static void Reset() { _looked = false; _shortcutId = null; }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    static string? ExpandAppId(string id)
    {
        if (id.Length > 40 && id[0] == '{' && id.IndexOf("}\\", StringComparison.Ordinal) is int end and > 0
            && Guid.TryParse(id[..(end + 1)], out var guid))
        {
            if (SHGetKnownFolderPath(ref guid, 0, IntPtr.Zero, out var p) != 0) return null;
            try { return Path.Combine(System.Runtime.InteropServices.Marshal.PtrToStringUni(p)!, id[(end + 2)..]); }
            finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p); }
        }
        return id.Contains('\\') && id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? id : null;
    }

    readonly Action<string> _onActivated;
    readonly Queue<ToastNotification> _alive = new(); // keep references so Activated still fires
    ToastNotifier? _notifier;

    public ToastSink(Action<string> onActivated) => _onActivated = onActivated;

    /// <summary>Registers the app id. False = toasts don't work here, use the tray balloon.</summary>
    public bool TryInit()
    {
        try
        {
            Register();
            _notifier = ToastNotificationManager.CreateToastNotifier(AppId);
            // Not checking _notifier.Setting here: right after the first registration it can throw although
            // toasts work. Turned off in Windows is the user's choice anyway: respected, no balloon instead.
            return true;
        }
        catch { return false; }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    static extern int SHQueryUserNotificationState(out int state);

    /// <summary>
    /// Why Windows is not putting notices on the screen right now, or null when it is.
    /// With "Não incomodar" on (or a full screen app, a presentation), notices still arrive,
    /// but only in the notification center (the bell next to the clock), without a banner.
    /// </summary>
    public static string? BannersHeldBack()
    {
        try
        {
            if (SHQueryUserNotificationState(out int s) != 0) return null;
            return s switch
            {
                2 => "O \"Não incomodar\" do Windows está ligado (ou há algo em tela cheia)",
                3 => "Há um jogo ou vídeo em tela cheia",
                4 => "O Windows está no modo de apresentação",
                6 => "O Windows está no horário de silêncio",
                7 => "Há um app em tela cheia",
                _ => null, // 5 = shows notices; 1 = locked / screensaver
            };
        }
        catch { return null; }
    }

    /// <summary>"Ativado", "desligado para o Orbit"…: for the settings page.</summary>
    public static string Status()
    {
        try
        {
            Register();
            return ToastNotificationManager.CreateToastNotifier(AppId).Setting switch
            {
                NotificationSetting.Enabled => "",
                NotificationSetting.DisabledForApplication => "As notificações do Orbit estão desligadas no Windows (Configurações > Sistema > Notificações).",
                NotificationSetting.DisabledForUser => "As notificações estão desligadas no Windows (Configurações > Sistema > Notificações).",
                NotificationSetting.DisabledByGroupPolicy => "Uma política do Windows bloqueia notificações neste PC.",
                _ => "O Windows não está mostrando notificações agora.",
            };
        }
        catch (Exception ex) { return "Notificações do Windows indisponíveis: " + ex.Message; }
    }

    static void Register()
    {
        using var k = Registry.CurrentUser.CreateSubKey(RegKey);
        k.SetValue("DisplayName", App.Name);
        var icon = IconFile();
        if (icon != null) k.SetValue("IconUri", icon);
        k.SetValue("ShowInSettings", 1, RegistryValueKind.DWord);
    }

    public static void Unregister()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(RegKey, throwOnMissingSubKey: false); } catch { }
    }

    /// <summary>The logo as a PNG in %APPDATA%\Orbit, for the toast and the Windows notification settings.</summary>
    static string? IconFile()
    {
        try
        {
            var path = Path.Combine(Config.AppConfig.Dir, "orbit-icon.png");
            if (File.Exists(path)) return path;
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Orbit-256.png"));
            if (res == null) return null;
            Directory.CreateDirectory(Config.AppConfig.Dir);
            using var f = File.Create(path);
            res.Stream.CopyTo(f);
            return path;
        }
        catch { return null; }
    }

    public void Show(Notice n)
    {
        if (_notifier == null) return;
        string arg = n.Activation ?? "open";
        string xml =
            $"<toast launch=\"{Esc(arg)}\" activationType=\"foreground\"{(n.Level == NotifyLevel.Critical ? " scenario=\"reminder\"" : "")}>" +
            "<visual><binding template=\"ToastGeneric\">" +
            $"<text>{Esc(n.Title)}</text>" +
            (string.IsNullOrEmpty(n.Body) ? "" : $"<text>{Esc(n.Body)}</text>") +
            "</binding></visual>" +
            "<actions>" +
            $"<action content=\"{Esc(Loc.T("Abrir"))}\" arguments=\"{Esc(arg)}\" activationType=\"foreground\"/>" +
            $"<action content=\"{Esc(Loc.T("Dispensar"))}\" arguments=\"dismiss\" activationType=\"system\"/>" +
            "</actions>" +
            (n.Level == NotifyLevel.Info ? "<audio silent=\"true\"/>" : "") +
            "</toast>";
        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            var toast = new ToastNotification(doc) { Tag = Math.Abs(n.Title.GetHashCode()).ToString(), Group = "orbit" };
            toast.Activated += (_, e) =>
            {
                var a = (e as ToastActivatedEventArgs)?.Arguments;
                if (!string.IsNullOrEmpty(a) && a != "dismiss") _onActivated(a);
            };
            _alive.Enqueue(toast);
            while (_alive.Count > 30) _alive.Dequeue();
            _notifier.Show(toast);
        }
        catch (Exception ex) { App.LogError(ex); }
    }

    static string Esc(string s) => SecurityElement.Escape(s) ?? "";
}

/// <summary>The tray balloon: no buttons, a click opens the widget.</summary>
public sealed class BalloonSink(Func<WinForms.NotifyIcon?> tray) : INotificationSink
{
    public void Show(Notice n)
    {
        var t = tray();
        if (t == null) return;
        t.ShowBalloonTip(6000, n.Title, string.IsNullOrEmpty(n.Body) ? " " : n.Body,
            n.Level == NotifyLevel.Critical ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);
    }
}
