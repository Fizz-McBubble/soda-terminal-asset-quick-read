using System.Globalization;

namespace Soda.AssetQuickRead.Setup;

/// <summary>Display language only. Game language, client routing and diagnostic fields are independent.</summary>
internal static class NativeUi
{
    public static bool IsEnglish { get; private set; }

    public static string[] Configure(string[] args, bool testMode = false)
    {
        var explicitLocale = args.Length >= 2 && args[0] == "--lang" ? Parse(args[1]) : null;
        IsEnglish = explicitLocale
            ?? Parse(Environment.GetEnvironmentVariable("SODA_NATIVE_UI_LANGUAGE"))
            ?? (!testMode && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "zh");
        Environment.SetEnvironmentVariable("SODA_NATIVE_UI_LANGUAGE", IsEnglish ? "en" : "zh-CN");
        return explicitLocale.HasValue ? args[2..] : args;
    }

    private static bool? Parse(string? value)
    {
        if (value is null) return null;
        var language = value.ToLowerInvariant();
        return language switch
        {
            "en" or "en-us" or "en-gb" => true,
            "zh" or "zh-cn" or "zh-hans" => false,
            _ => null,
        };
    }

    public static string Text(string chinese, string english) => IsEnglish ? english : chinese;
}
