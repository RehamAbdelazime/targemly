// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Threading;
using Targemly.App.Controls;
using Targemly.App.Services;
using Targemly.Core;
using Targemly.Shell;
using Targemly.Translation;
using Microsoft.Win32;


namespace Targemly.App.Views;

/// <summary>Targemly: OcrRegion UI behavior.</summary>
public partial class MainView
{
    private void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        selectedPreset = tag;

        loading = true;
        switch (tag)
        {
            case "Auto":
                // Altyazının yeri kendiliğinden bulunur; aşağıdaki kutu yalnız elle seçimde kullanılır.
                ShortcutPresetText.Text = UiText.L("Automatic");
                controller.Settings = controller.Settings with { AutoRegion = true };
                if (OcrBoxBorder != null) OcrBoxBorder.Visibility = Visibility.Collapsed;
                loading = false;
                return;
            case "BottomCenter":
                CropTopSlider.Value = 0.72;
                CropBottomSlider.Value = 0.85;
                CropLeftSlider.Value = 0.16;
                CropRightSlider.Value = 0.84;
                ShortcutPresetText.Text = UiText.L("Bottom center");
                break;
            case "BottomWide":
                CropTopSlider.Value = 0.65;
                CropBottomSlider.Value = 0.94;
                CropLeftSlider.Value = 0.08;
                CropRightSlider.Value = 0.92;
                ShortcutPresetText.Text = UiText.L("Wide bottom");
                break;
            case "FullBottom":
                CropTopSlider.Value = 0.50;
                CropBottomSlider.Value = 0.98;
                CropLeftSlider.Value = 0.02;
                CropRightSlider.Value = 0.98;
                ShortcutPresetText.Text = UiText.L("Lower half");
                break;
            case "TopBanner":
                CropTopSlider.Value = 0.03;
                CropBottomSlider.Value = 0.22;
                CropLeftSlider.Value = 0.08;
                CropRightSlider.Value = 0.92;
                ShortcutPresetText.Text = UiText.L("Top banner");
                break;
            case "Custom":
                ShortcutPresetText.Text = UiText.L("Custom region");
                break;
        }

        controller.Settings = controller.Settings with
        {
            AutoRegion = false,
            Region = new CropRegion(CropTopSlider.Value, CropBottomSlider.Value, CropLeftSlider.Value, CropRightSlider.Value)
        };
        UpdateOcrBox();
        loading = false;
    }

    private void OnCropSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        selectedPreset = "Custom";
        ShortcutPresetText.Text = UiText.L("Custom region");

        controller.Settings = controller.Settings with
        {
            AutoRegion = false,
            Region = new CropRegion(CropTopSlider.Value, CropBottomSlider.Value, CropLeftSlider.Value, CropRightSlider.Value)
        };
        UpdateOcrBox();
    }

    private void OnOcrCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateOcrBox();
    }

    private void UpdateOcrBox()
    {
        if (OcrCanvas == null || OcrBoxBorder == null || CropTopSlider == null || CropBottomSlider == null || CropLeftSlider == null || CropRightSlider == null) return;
        OcrBoxBorder.Visibility = controller.Settings.AutoRegion ? Visibility.Collapsed : Visibility.Visible;
        var w = OcrCanvas.ActualWidth;
        var h = OcrCanvas.ActualHeight;
        if (w <= 10 || h <= 10)
        {
            w = 520;
            h = 230;
        }

        var top = CropTopSlider.Value;
        var bottom = CropBottomSlider.Value;
        var left = CropLeftSlider.Value;
        var right = CropRightSlider.Value;

        var boxX = left * w;
        var boxY = top * h;
        var boxW = Math.Max(40, (right - left) * w);
        var boxH = Math.Max(20, (bottom - top) * h);

        Canvas.SetLeft(OcrBoxBorder, boxX);
        Canvas.SetTop(OcrBoxBorder, boxY);
        OcrBoxBorder.Width = boxW;
        OcrBoxBorder.Height = boxH;

        if (CropTopLabel != null) CropTopLabel.Text = $"%{Math.Round(top * 100)}";
        if (CropBottomLabel != null) CropBottomLabel.Text = $"%{Math.Round(bottom * 100)}";
        if (CropLeftLabel != null) CropLeftLabel.Text = $"%{Math.Round(left * 100)}";
        if (CropRightLabel != null) CropRightLabel.Text = $"%{Math.Round(right * 100)}";
    }


}
