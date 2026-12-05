using System.Reflection;
using System.Resources;

internal static class LogText
{
    private static readonly Assembly MainAssembly = Assembly.GetExecutingAssembly();
    private static readonly ResourceManager English = new("FileTransfer.Localization.LogMessages", MainAssembly);
    private static readonly ResourceManager Japanese = new("FileTransfer.Localization.LogMessages.ja", MainAssembly);
    private static readonly ResourceManager TraditionalChinese = new("FileTransfer.Localization.LogMessages.zh-Hant", MainAssembly);

    public static string Get(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        var culture = CultureInfo.CurrentUICulture;
        while (!culture.Equals(CultureInfo.InvariantCulture))
        {
            if (string.Equals(culture.Name, "ja", StringComparison.OrdinalIgnoreCase))
            {
                var value = Japanese.GetString(key, CultureInfo.InvariantCulture);
                if (value is not null)
                {
                    return value;
                }
            }
            else if (string.Equals(culture.Name, "zh-Hant", StringComparison.OrdinalIgnoreCase))
            {
                var value = TraditionalChinese.GetString(key, CultureInfo.InvariantCulture);
                if (value is not null)
                {
                    return value;
                }
            }

            culture = culture.Parent;
        }

        return English.GetString(key, CultureInfo.InvariantCulture) ?? key;
    }
}

internal static class RuntimeLanguage
{
    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        "en",
        "ja",
        "zh-Hant"
    };

    public static string Apply(string? configuredLanguage)
    {
        var requested = string.IsNullOrWhiteSpace(configuredLanguage) ? "auto" : configuredLanguage.Trim();
        if (string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase))
        {
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture;
            return Normalize(CultureInfo.CurrentUICulture.Name);
        }

        var normalized = Normalize(requested);
        if (!Supported.Contains(normalized))
        {
            normalized = "en";
        }

        var culture = CultureInfo.GetCultureInfo(normalized);
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        return normalized;
    }

    private static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "en";
        }

        if (value.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
        {
            return "ja";
        }

        if (value.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-Hant";
        }

        return "en";
    }
}
