using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;

namespace AntigravityCleaner.Ui;

public static class UiText
{
    private static ResourceDictionary? _zh, _en;
    private static ResourceDictionary Chinese => _zh ??= Load("zh-CN");
    private static ResourceDictionary English => _en ??= Load("en-US");
    private static ResourceDictionary Load(string language) =>
        (ResourceDictionary)Application.LoadComponent(new Uri($"Ui/Strings.{language}.xaml", UriKind.Relative));

    internal static bool IsApplied { get; private set; }
    public static bool IsEnglish { get; private set; }
    public static bool ResolveInitialEnglish(string? savedLanguage) => savedLanguage switch
    {
        "zh-CN" => false, "en-US" => true,
        _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "zh"
    };

    public static void ApplyLanguage(bool isEnglish)
    {
        IsApplied = true;
        IsEnglish = isEnglish;
        var active = isEnglish ? English : Chinese;
        if (Application.Current?.Resources.MergedDictionaries is not { } merged) return;
        for (int i = 0; i < merged.Count; i++)
        {
            var src = merged[i].Source?.OriginalString;
            if (merged[i] != _zh && merged[i] != _en && src?.EndsWith("Strings.zh-CN.xaml", StringComparison.OrdinalIgnoreCase) != true
                && src?.EndsWith("Strings.en-US.xaml", StringComparison.OrdinalIgnoreCase) != true) continue;
            if (merged[i] != active) merged[i] = active;
            return;
        }
        merged.Add(active);
    }

    public static string Get(string key) =>
        (string)(IsEnglish ? English : Chinese)[key.StartsWith("Str.", StringComparison.Ordinal) ? key : "Str." + key];
    public static string Format(string key, params object[] args)
    {
        string template = Get(key);
        if (IsEnglish)
        {
            for (int i = 0; i < args.Length; i++)
                if (args[i].ToString() == "1")
                    template = Regex.Replace(template, @"(\{" + i + @"(?::N0)?\} (?:main )?)(chats|subchats|files|items|groups|categories|days|processes|entries|lines|times)\b",
                        m => m.Groups[1].Value + (m.Groups[2].Value switch
                        { "categories" => "category", "entries" => "entry", "processes" => "process", var noun => noun[..^1] }));
        }
        string formatted = string.Format(IsEnglish ? CultureInfo.GetCultureInfo("en-US") : CultureInfo.CurrentCulture, template, args);
        if (!IsEnglish && formatted.Contains("AGY CLI", StringComparison.Ordinal))
            formatted = Regex.Replace(formatted, @"(?<=[\u4e00-\u9fff])(?=AGY CLI)|(?<=AGY CLI)(?=[\u4e00-\u9fff])", " ");
        return formatted;
    }

    // Translate only engine-generated labels. Chat titles, file paths and audit logs are user data.
    private static readonly Lazy<Dictionary<string, string>> Labels = new(() => Chinese.Keys.Cast<string>()
        .Where(k => k.StartsWith("Str.Core.", StringComparison.Ordinal))
        .ToDictionary(k => (string)Chinese[k], k => (string)English[k]));
    private static readonly Lazy<Regex> Phrases = new(() => new Regex(string.Join("|", Labels.Value.Keys
        .OrderByDescending(s => s.Length).Select(s => Regex.Escape(s).Replace(@"\{0}", @"\d+")))));

    public static string Localize(string text)
    {
        if (!IsEnglish || text.Length == 0) return text;
        if (Labels.Value.TryGetValue(text, out var label)) return label;
        return Phrases.Value.Replace(text, m =>
        {
            if (Labels.Value.TryGetValue(m.Value, out string? value)) return value;
            var number = Regex.Match(m.Value, @"\d+").Value;
            return Labels.Value[m.Value.Replace(number, "{0}")].Replace("{0}", number);
        });
    }

    public static string LocalizeTaskState(string state) => state switch
    {
        "Ready" or "Running" or "Disabled" or "Queued" or "Unknown" => Get("State." + state),
        _ => Localize(state)
    };

    public static string LocalizeActionReason(string reason)
    {
        if (!IsEnglish) return reason;
        var idle = Regex.Match(reason, @"(?: · 工作流第 \d+ 步)? · (?:(?:原对话已消失且)?闲置 \d+ 天|已勾选提前清理)");
        return idle.Success ? reason[..idle.Index] + Localize(reason[idle.Index..]) : Localize(reason);
    }
}
