// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>Pure OCR post-processing; the ordering of existing filters is intentional.</summary>
internal static class SubtitleReadingFilter
{
    public static Reading Apply(Reading raw, TextBox area, Func<string, bool>? wordCheck,
        Func<Reading, TextBox, Reading>? filter, bool tidySpeakersAndHeadings)
    {
        // Kumanda ipuçları ("R2 Swing") altyazı değildir; çevrilmez, yeri de altyazının yerine katılmaz.
        // Yazı tanımanın uydurduğu sözcük çöpleri ("ou$3e") de çevirmene gitmez.
        // Alandaki menü ve köşe göstergeleri de altyazı değildir; yalnız altyazı bloğu çevrilir ve kutusu ona göre olur.
        var cleaned = raw.WithoutButtonPrompts().WithoutOcrNoise();
        // Karışan harfler ("nol" → "not", "Io" → "to") sözcük denetimi varsa onarılır.
        if (wordCheck is not null)
            cleaned = new Reading(cleaned.Lines.Select(line => line with { Text = OcrConfusions.Repair(line.Text, wordCheck) }));
        // Uygulama altyazı satırlarını kendisi seçebilir (otomatik algılama): okunan alan geniştir, satırlar süzülür.
        if (filter is not null) cleaned = filter(cleaned, area);
        var reading = cleaned.SubtitleBlock(area);
        // Ayrı satırdaki konuşmacı adı söze eklenir; yalnız başlık ve ekran yazısından oluşan okuma çevrilmez.
        if (tidySpeakersAndHeadings) reading = reading.WithSpeakerLine().WithoutHeadings();
        // Büyük harfli addaki küçük okunan harfler ("ENzo:") paketten gelen çeviride de düzgün görünsün.
        // Art arda iki addan öndeki ("HSS: GAETANO: …") sahneden okunan çöptür.
        static string Labels(string text) => SpeakerNames.FixLabelCaps(SpeakerNames.WithoutLeadingJunkLabel(text));
        if (reading.Lines.Any(line => Labels(line.Text) != line.Text))
            reading = new Reading(reading.Lines.Select(line => line with { Text = Labels(line.Text) }));

        return reading;
    }
}
