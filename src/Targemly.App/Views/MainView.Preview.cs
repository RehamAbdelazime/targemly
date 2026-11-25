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

/// <summary>Targemly: Preview UI behavior.</summary>
public partial class MainView
{
    private void UpdateLiveFrame(Targemly.Core.Frame frame)
    {
        // Render ONLY on the setup source step or an explicitly opened advanced-preview panel.
        // Translation capture/OCR runs independently and does not use this bitmap path.
        bool setupVisible = SetupWizardLayer.Visibility == Visibility.Visible &&
                            WizardSourceStep.Visibility == Visibility.Visible;
        bool advancedOcr = SettingsLayer.Visibility == Visibility.Visible &&
                           PanelOcrArea.Visibility == Visibility.Visible;
        bool advancedStyle = SettingsLayer.Visibility == Visibility.Visible &&
                             PanelDisplay.Visibility == Visibility.Visible;
        if (!setupVisible && !advancedOcr && !advancedStyle) return;
        if (Interlocked.CompareExchange(ref isRenderingLiveFrame, 1, 0) != 0) return;
        try
        {
            if ((DateTime.UtcNow - lastThumbnailUpdate).TotalMilliseconds < 200) return;
            lastThumbnailUpdate = DateTime.UtcNow;
            var bitmap = CreatePreviewBitmap(frame);
            if (setupVisible)
            {
                HomePreviewImage.Source = bitmap;
                HomePreviewPlaceholder.Visibility = Visibility.Collapsed;
            }
            if (advancedOcr)
            {
                LiveStreamImage.Source = bitmap;
                StreamPlaceholder.Visibility = Visibility.Collapsed;
            }
            if (advancedStyle) ObsStylePreviewImage.Source = bitmap;
        }
        catch { /* A failed UI thumbnail must not interrupt OCR or OBS streaming. */ }
        finally { Volatile.Write(ref isRenderingLiveFrame, 0); }
    }

    /// <summary>
    /// Create one small immutable WPF preview for all panels. The source frame stays
    /// full resolution for OCR; reducing only the visual thumbnail prevents large
    /// 1920x1080 bitmap copies from burdening the UI thread/GC every 200 ms.
    /// </summary>
    private static BitmapSource CreatePreviewBitmap(Targemly.Core.Frame frame)
    {
        const int maxWidth = 960, maxHeight = 540;
        if (frame.Width <= maxWidth && frame.Height <= maxHeight)
        {
            var original = BitmapSource.Create(frame.Width, frame.Height, 96, 96,
                PixelFormats.Bgra32, null, frame.Pixels, frame.Stride);
            original.Freeze();
            return original;
        }
        var scale = Math.Min((double)maxWidth / frame.Width, (double)maxHeight / frame.Height);
        var width = Math.Max(1, (int)Math.Round(frame.Width * scale));
        var height = Math.Max(1, (int)Math.Round(frame.Height * scale));
        var stride = checked(width * 4);
        var buffer = new byte[checked(stride * height)];
        // Nearest-neighbor preview is enough to choose a capture source and OCR area.
        // No System.Drawing allocation and no extra capture or OCR request.
        for (int y = 0; y < height; y++)
        {
            var sourceY = Math.Min(frame.Height - 1, (int)((long)y * frame.Height / height));
            var sourceRow = sourceY * frame.Stride;
            var targetRow = y * stride;
            for (int x = 0; x < width; x++)
            {
                var sourceX = Math.Min(frame.Width - 1, (int)((long)x * frame.Width / width));
                var input = sourceRow + sourceX * 4;
                var output = targetRow + x * 4;
                buffer[output] = frame.Pixels[input];
                buffer[output + 1] = frame.Pixels[input + 1];
                buffer[output + 2] = frame.Pixels[input + 2];
                buffer[output + 3] = frame.Pixels[input + 3];
            }
        }
        var result = BitmapSource.Create(width, height, 96, 96,
            PixelFormats.Bgra32, null, buffer, stride);
        result.Freeze();
        return result;
    }


}
