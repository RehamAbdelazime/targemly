// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;

namespace Targemly.Core;

/// <summary>
/// Compatibility adapter for component labels. The actual bilingual desktop
/// catalog lives in Targemly.App.Localization.UiText. Gameplay text is never
/// processed through this adapter.
/// </summary>
public sealed class Localizer
{
    private readonly string language;

    private Localizer(string language) => this.language = language;

    public static Localizer ForLanguage(string language) => new("en");

    /// <summary>Windows'un arayüz diline göre: English UI catalog.</summary>
    public static Localizer Current { get; } = ForLanguage(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

    public string Language => language;

    public string this[string key] => key switch
    {
        "sec" => "s",
        "Step %lld of %lld" => "Step %1$lld of %2$lld",
        _ => key
    };

    /// <summary>xcstrings biçim belirteçlerini (%@, %lld, %1$@ …) verilen değerlerle doldurur.</summary>
    public string Format(string key, params object[] args) => Fill(this[key], args);

    internal static string Fill(string format, object[] args)
    {
        var result = new StringBuilder();
        var next = 0;
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%' || i + 1 >= format.Length) { result.Append(format[i]); continue; }
            if (format[i + 1] == '%') { result.Append('%'); i++; continue; }
            var j = i + 1;
            var position = -1;
            var digits = j;
            while (digits < format.Length && char.IsDigit(format[digits])) digits++;
            if (digits > j && digits < format.Length && format[digits] == '$')
            {
                position = int.Parse(format.AsSpan(j, digits - j), CultureInfo.InvariantCulture) - 1;
                j = digits + 1;
            }
            // Uzunluk belirteçleri (l, ll, h) atlanır; ardından gelen harf türdür.
            while (j < format.Length && format[j] is 'l' or 'h' or 'q' or 'z') j++;
            if (j >= format.Length || !"@dDiuUxXfgs".Contains(format[j])) { result.Append(format[i]); continue; }
            var index = position >= 0 ? position : next++;
            result.Append(index < args.Length ? Convert.ToString(args[index], CultureInfo.CurrentCulture) : "");
            i = j;
        }
        return result.ToString();
    }
}
