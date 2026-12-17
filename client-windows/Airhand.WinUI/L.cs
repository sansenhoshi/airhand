using System.Globalization;

namespace Airhand.WinUI;

internal static class L
{
    internal const string SystemLanguage = "system";
    internal const string Chinese = "zh-CN";
    internal const string English = "en-US";

    internal static string LanguageTag { get; private set; } = Resolve(SystemLanguage, CultureInfo.CurrentUICulture);
    internal static bool IsChinese => LanguageTag == Chinese;
    internal static event Action? Changed;

    internal static string Normalize(string? preference) => preference is Chinese or English ? preference : SystemLanguage;

    internal static string Resolve(string? preference, CultureInfo systemLanguage) => Normalize(preference) switch
    {
        Chinese => Chinese,
        English => English,
        _ => systemLanguage.TwoLetterISOLanguageName == "zh" ? Chinese : English
    };

    // Called on the UI thread after a preference has been loaded or saved.
    internal static void Apply(string preference)
    {
        string tag = Resolve(preference, CultureInfo.CurrentUICulture);
        if (tag == LanguageTag) return;
        LanguageTag = tag;
        Changed?.Invoke();
    }

    internal static string Text(string chinese, string english) => IsChinese ? chinese : english;
    internal static string Format(string chinese, string english, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Text(chinese, english), args);
}
