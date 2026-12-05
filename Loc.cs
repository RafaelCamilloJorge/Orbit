using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TokenGauge;

/// <summary>
/// Portuguese is the source language: every text in the code is the Portuguese one, and
/// <see cref="T"/> swaps it for the English line from Strings.en.json when the language is English.
/// A text missing from the dictionary simply stays in Portuguese.
/// </summary>
public static class Loc
{
    static Dictionary<string, string> _en = new();

    /// <summary>"pt" or "en".</summary>
    public static string Language { get; private set; } = "pt";
    public static bool English => Language == "en";

    /// <summary>Portuguese when Windows is in Portuguese, English otherwise.</summary>
    public static string SystemLanguage =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pt" ? "pt" : "en";

    /// <summary>Picks the language from config.json ("language"), or the Windows one. Call once at startup.</summary>
    public static void Init(string configPath)
    {
        string? lang = null;
        try
        {
            if (File.Exists(configPath))
                lang = JsonNode.Parse(File.ReadAllText(configPath),
                    documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })?["language"]?.GetValue<string>();
        }
        catch { /* a broken config is reported elsewhere */ }
        Set(lang is "pt" or "en" ? lang : SystemLanguage);
    }

    public static void Set(string language)
    {
        Language = language == "en" ? "en" : "pt";
        if (English && _en.Count == 0) _en = Load();
    }

    static Dictionary<string, string> Load()
    {
        try
        {
            using var s = typeof(Loc).Assembly.GetManifestResourceStream("TokenGauge.Strings.en.json");
            if (s == null) return new();
            return JsonSerializer.Deserialize<Dictionary<string, string>>(s,
                new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) ?? new();
        }
        catch { return new(); }
    }

    /// <summary>The text in the current language.</summary>
    public static string T(string? pt)
    {
        if (string.IsNullOrEmpty(pt) || !English) return pt ?? "";
        return _en.TryGetValue(pt, out var en) ? en : pt;
    }

    /// <summary>A text with values: the key is the Portuguese format ("há {0} min").</summary>
    public static string F(string ptFormat, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, T(ptFormat), args);
}
