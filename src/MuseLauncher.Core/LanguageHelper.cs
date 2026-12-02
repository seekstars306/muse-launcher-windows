using System.Globalization;

namespace MuseLauncher.Core;

/// <summary>
/// 应用内多语言偏好规范化与解析工具。
/// 支持：system（跟随系统，中文系统显示简体中文，其余回退英文）、zh（简体中文）、en（English）。
/// 后续扩展其他语言时，只需在本类登记语言代码并在 Strings 中补充对应文案表。
/// </summary>
public static class LanguageHelper
{
    public const string System = "system";
    public const string Zh = "zh";
    public const string En = "en";

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return System;
        var s = raw.Trim().ToLowerInvariant().Replace('_', '-');
        if (s is System or "auto" or "default") return System;
        if (s == Zh || s.StartsWith("zh-", StringComparison.Ordinal)) return Zh;
        if (s == En || s.StartsWith("en-", StringComparison.Ordinal)) return En;
        return System;
    }

    public static string ResolveEffective(string? preference, string? systemCultureName = null)
    {
        var norm = Normalize(preference);
        if (norm == Zh) return Zh;
        if (norm == En) return En;

        var sys = (systemCultureName ?? CultureInfo.CurrentUICulture.Name).Trim().ToLowerInvariant().Replace('_', '-');
        if (sys == Zh || sys.StartsWith("zh-", StringComparison.Ordinal)) return Zh;
        return En;
    }

    public static string ToBrowserLocaleTag(string? preference, string? systemCultureName = null)
        => ResolveEffective(preference, systemCultureName) == Zh ? "zh-CN" : "en-US";
}
