using System.Globalization;

namespace PspRemote.Host;

/// <summary>Interface language values stored in config.json.</summary>
public static class UiLanguage
{
    public const string Auto = "auto";
    public const string Chinese = "zh";
    public const string English = "en";
}

/// <summary>
/// The UI's two languages. Every user-visible string is written as a Chinese/English pair at its use site:
/// <c>L.T("中文", "English")</c>. Logs stay English.
/// </summary>
internal static class L
{
    /// <summary>Until <see cref="Apply"/> runs (e.g. a command-line error dialog), follow the Windows display language.</summary>
    public static bool English { get; private set; } = !IsChineseCulture();

    /// <summary>"zh", "en", or anything else for the Windows display language.</summary>
    public static void Apply(string? language) => English = language switch
    {
        UiLanguage.English => true,
        UiLanguage.Chinese => false,
        _ => !IsChineseCulture(),
    };

    public static string T(string zh, string en) => English ? en : zh;

    private static bool IsChineseCulture() => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
}
