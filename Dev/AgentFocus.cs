using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace TokenGauge.Dev;

/// <summary>
/// Takes you to where an agent session runs: VS Code by folder, the Claude or Codex app window,
/// or the terminal. Never starts a new session by itself; when there is no window to bring forward
/// it returns false and the caller offers the folder, VS Code and the resume command instead.
/// </summary>
public static class AgentFocus
{
    /// <summary>Process names of the apps that host each kind of session.</summary>
    static string[] AppsFor(string source, string tool) => source switch
    {
        "claude-desktop" => new[] { "claude", "Claude" },
        "codex-app" => new[] { "Codex", "ChatGPT" },
        "claude-vscode" or "vscode" => new[] { "Code", "Cursor" },
        "jetbrains" => new[] { "idea64", "rider64", "pycharm64", "webstorm64" },
        _ => new[] { "WindowsTerminal", "wezterm-gui", "alacritty", "pwsh", "powershell", "cmd" },
    };

    /// <summary>Brings the session's window forward. True if a window was found.</summary>
    public static bool Go(string source, string tool, string? folder)
    {
        // VS Code: "code <folder>" focuses the window that already has that folder open
        if (source is "claude-vscode" or "vscode" && folder != null && Directory.Exists(folder) && RunCode(folder))
            return true;

        foreach (var name in AppsFor(source, tool))
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    var h = p.MainWindowHandle;
                    if (h == IntPtr.Zero) continue;
                    // for an editor, prefer the window whose title has the folder name
                    if (folder != null && source is "claude-vscode" or "vscode" or "jetbrains" &&
                        !p.MainWindowTitle.Contains(Path.GetFileName(folder.TrimEnd('\\', '/')), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (BringToFront(h)) return true;
                }
            }
        }
        return false;
    }

    /// <summary>Opens the folder in VS Code (new window or the one that has it).</summary>
    public static bool RunCode(string folder)
    {
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c code \"{folder}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            return true;
        }
        catch { return false; }
    }

    /// <summary>The session id from the transcript file: Claude "&lt;uuid&gt;.jsonl", Codex "rollout-…-&lt;uuid&gt;.jsonl".</summary>
    public static string? SessionId(string transcriptPath)
    {
        var m = Regex.Match(Path.GetFileNameWithoutExtension(transcriptPath),
            @"([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>The command that resumes the session in a terminal, e.g. cd "C:\repo"; claude --resume &lt;id&gt;.</summary>
    public static string? ResumeCommand(string tool, string transcriptPath, string? folder)
    {
        if (SessionId(transcriptPath) is not { } id) return null;
        string cmd = tool == "Codex" ? $"codex resume {id}" : $"claude --resume {id}";
        return folder != null ? $"cd \"{folder}\"; {cmd}" : cmd;
    }

    // ── focus: Windows only lets the foreground app hand focus over, so borrow its input queue for a moment ──

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr pid);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);

    public static bool BringToFront(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, 9 /* SW_RESTORE */);
        var fg = GetForegroundWindow();
        uint me = GetCurrentThreadId(), them = GetWindowThreadProcessId(fg, IntPtr.Zero);
        bool attached = them != 0 && them != me && AttachThreadInput(me, them, true);
        try
        {
            BringWindowToTop(h);
            return SetForegroundWindow(h);
        }
        finally
        {
            if (attached) AttachThreadInput(me, them, false);
        }
    }
}
