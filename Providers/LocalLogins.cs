using System;
using System.Collections.Generic;
using System.IO;

namespace TokenGauge.Providers;

/// <summary>What the AI tools on this PC are already logged into (only checks that the files exist).</summary>
public static class LocalLogins
{
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string ClaudeDir =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } d ? d : Path.Combine(Home, ".claude");

    public static string CodexDir =>
        Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } d ? d : Path.Combine(Home, ".codex");

    public static bool HasClaude => File.Exists(Path.Combine(ClaudeDir, ".credentials.json"));

    /// <summary>Logged in, or at least has session logs the usage can be read from.</summary>
    public static bool HasCodex =>
        File.Exists(Path.Combine(CodexDir, "auth.json")) || Directory.Exists(Path.Combine(CodexDir, "sessions"));

    /// <summary>Connector ids worth adding on first run.</summary>
    public static IEnumerable<string> Detected()
    {
        if (HasClaude) yield return "claude";
        if (HasCodex) yield return "codex";
    }
}
