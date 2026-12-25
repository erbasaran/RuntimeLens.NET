using System.Collections.Concurrent;
using System.Text.Json;

namespace RuntimeLens.Dashboard.Localization;

public sealed record DashboardLanguageInfo(string Code, string NativeName, string EnglishName, string Direction);

/// <summary>
/// Texts of the dashboard. Each language is an embedded JSON file in <c>Localization/Locales</c> that is read on first use.
/// </summary>
public static class DashboardLocalization
{
    private const string DefaultLanguage = "en";

    public static readonly IReadOnlyList<DashboardLanguageInfo> SupportedLanguages = new[]
    {
        new DashboardLanguageInfo("en", "English", "English", "ltr"),
        new DashboardLanguageInfo("tr", "Türkçe", "Turkish", "ltr"),
        new DashboardLanguageInfo("de", "Deutsch", "German", "ltr"),
        new DashboardLanguageInfo("fr", "Français", "French", "ltr"),
        new DashboardLanguageInfo("ar", "العربية", "Arabic", "rtl")
    };

    private static readonly ConcurrentDictionary<string, Dictionary<string, string>> Translations = new(StringComparer.Ordinal);

    /// <summary>Returns the supported code for a language or culture name, for example <c>de</c> for <c>de-DE</c>, and <c>en</c> if it is not supported.</summary>
    public static string NormalizeLanguage(string? lang)
    {
        return Find(lang)?.Code ?? DefaultLanguage;
    }

    /// <summary>Resolves the configured languages in their order. An empty configuration selects all languages.</summary>
    /// <exception cref="ArgumentException">A language is not available.</exception>
    internal static IReadOnlyList<DashboardLanguageInfo> SelectLanguages(IEnumerable<string>? configured)
    {
        var selected = new List<DashboardLanguageInfo>();
        foreach (var name in configured ?? [])
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var language = Find(name)
                ?? throw new ArgumentException($"The dashboard language '{name}' is not available. Available languages: {string.Join(", ", SupportedLanguages.Select(l => l.Code))}.", nameof(configured));
            if (!selected.Contains(language)) selected.Add(language);
        }
        return selected.Count > 0 ? selected : SupportedLanguages;
    }

    private static DashboardLanguageInfo? Find(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return null;
        var code = lang.Trim().ToLowerInvariant();
        var separator = code.IndexOfAny(['-', '_']);
        if (separator > 0) code = code[..separator];
        return SupportedLanguages.FirstOrDefault(l => l.Code == code);
    }

    /// <summary>Returns the preferred language if it is offered, otherwise the first offered one.</summary>
    internal static string SelectDefault(string? preferred, IReadOnlyList<DashboardLanguageInfo> offered)
        => Find(preferred) is { } language && offered.Contains(language) ? language.Code : offered[0].Code;

    public static bool IsRtl(string? lang)
    {
        var code = NormalizeLanguage(lang);
        return SupportedLanguages.First(l => l.Code == code).Direction == "rtl";
    }

    public static string Get(string key, string lang = DefaultLanguage)
    {
        if (GetAll(lang).TryGetValue(key, out var value)) return value;
        return GetAll(DefaultLanguage).TryGetValue(key, out var fallback) ? fallback : key;
    }

    public static Dictionary<string, string> GetAll(string lang = DefaultLanguage)
        => Translations.GetOrAdd(NormalizeLanguage(lang), Load);

    public static Dictionary<string, Dictionary<string, string>> GetAllLocales()
        => SupportedLanguages.ToDictionary(l => l.Code, l => GetAll(l.Code), StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, string> Load(string code)
    {
        var name = $"RuntimeLens.Dashboard.Locales.{code}.json";
        using var stream = typeof(DashboardLocalization).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded language file '{name}' is missing.");
        using var document = JsonDocument.Parse(stream);

        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            texts[entry.Name] = entry.Value.GetString() ?? entry.Name;
        }
        return texts;
    }
}
