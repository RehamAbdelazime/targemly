// SPDX-License-Identifier: AGPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using Targemly.Shell;

namespace Targemly.App.Controls;

// Ortak bileşenler (docs/TASARIM.md). Görünümleri Theme/Styles.xaml'daki şablonlarda; ölçü ve renkler
// tokens.json'dan gelen kaynaklardan. Mac'teki bileşenlerle aynı adları taşır.

/// <summary>Sihirbaz adımlarının ortak düzeni: simge rozeti, başlık, açıklama, içerik.</summary>
public class StepLayout : ContentControl
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(StepLayout));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(StepLayout));
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(nameof(Message), typeof(string), typeof(StepLayout));

    static StepLayout() => DefaultStyleKeyProperty.OverrideMetadata(typeof(StepLayout), new FrameworkPropertyMetadata(typeof(StepLayout)));

    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Message { get => (string)GetValue(MessageProperty); set => SetValue(MessageProperty, value); }
}

/// <summary>Başlıklı ya da başlıksız içerik kartı.</summary>
public class Card : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(Card));

    static Card() => DefaultStyleKeyProperty.OverrideMetadata(typeof(Card), new FrameworkPropertyMetadata(typeof(Card)));

    public string? Title { get => (string?)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
}

/// <summary>Numaralı talimat satırı.</summary>
public class NumberedRow : Control
{
    public static readonly DependencyProperty NumberProperty = DependencyProperty.Register(nameof(Number), typeof(int), typeof(NumberedRow));
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(NumberedRow));

    static NumberedRow() => DefaultStyleKeyProperty.OverrideMetadata(typeof(NumberedRow), new FrameworkPropertyMetadata(typeof(NumberedRow)));

    public int Number { get => (int)GetValue(NumberProperty); set => SetValue(NumberProperty, value); }
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
}

/// <summary>Renkli durum noktası, adı ve değeri.</summary>
public class StatusRow : Control
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(StatusRow));
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(string), typeof(StatusRow));
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(nameof(Tone), typeof(StatusTone), typeof(StatusRow));

    static StatusRow() => DefaultStyleKeyProperty.OverrideMetadata(typeof(StatusRow), new FrameworkPropertyMetadata(typeof(StatusRow)));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Value { get => (string)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public StatusTone Tone { get => (StatusTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }
}

/// <summary>Segoe Fluent Icons simge adları (Mac'teki SF Symbols karşılıkları).</summary>
public static class Glyphs
{
    public const string Captions = "";
    public const string People = "";
    public const string Person = "";
    public const string Controller = "";
    public const string Seal = "";
    public const string Download = "";
    public const string Play = "";
    public const string Stop = "";
    public const string Settings = "";
    public const string Check = "";
    public const string Warning = "";
}
