using System;
using System.Globalization;

namespace Pulsar;

public enum UiLanguage
{
    Auto = 0,
    ChineseSimplified = 1,
    English = 2,
}

/// <summary>
/// Lightweight runtime UI & notification localization helper (English / Simplified Chinese).
/// Changes take effect immediately without reloading the plugin.
/// </summary>
internal static class L
{
    private static readonly bool SystemIsChinese =
        CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    private static volatile UiLanguage configured = UiLanguage.Auto;

    public static UiLanguage Configured => configured;

    public static bool IsChinese => configured switch
    {
        UiLanguage.ChineseSimplified => true,
        UiLanguage.English => false,
        _ => SystemIsChinese,
    };

    public static void SetLanguage(UiLanguage language)
    {
        configured = language;
    }

    public static string T(string en, string zh) => IsChinese ? zh : en;
}
