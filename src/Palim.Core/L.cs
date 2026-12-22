using System.Globalization;

namespace Palim.Core;

/// <summary>
/// Texts shown to the user. The Japanese text in the code is the key; other languages are tables here.
/// Japanese Windows gets Japanese, everything else English. PALIM_LANG overrides it for testing.
/// To add a language, add a table and pick it in <see cref="Table"/>.
/// </summary>
public static class L
{
    public static string Language { get; } =
        (Environment.GetEnvironmentVariable("PALIM_LANG") is { Length: > 0 } chosen
            ? chosen : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName) == "ja" ? "ja" : "en";

    private static readonly IReadOnlyDictionary<string, string>? Table = Language == "ja" ? null : Translations.English;

    public static string T(string text) => Table != null && Table.TryGetValue(text, out var translated) ? translated : text;

    /// <summary>For text with values. The key is the composite format, such as "{0}件".</summary>
    public static string F(FormattableString text) => string.Format(CultureInfo.CurrentCulture, T(text.Format), text.GetArguments());
}
