// SPDX-License-Identifier: AGPL-3.0-only

namespace Targemly.Core;

/// <summary>BGRA (piksel başına 4 bayt) görüntü. Video capture frames ve kırpılmış bölgeler.</summary>
public sealed class Frame(byte[] pixels, int width, int height, int stride)
{
    public byte[] Pixels { get; } = pixels;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride { get; } = stride;

    public static Frame Blank(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        int stride = checked(width * 4);
        return new Frame(new byte[checked(stride * height)], width, height, stride);
    }

    /// <summary>Return this frame if already tightly packed, otherwise copy only the active pixels.</summary>
    public Frame Packed()
    {
        int rowBytes = checked(Width * 4);
        int length = checked(rowBytes * Height);
        if (Stride == rowBytes && Pixels.Length == length) return this;
        return Crop(0, 0, Width, Height);
    }

    /// <summary>Yerel kodun verdiği tamponun kopyası (tampon yalnız geri çağrı süresince geçerlidir).</summary>
    public static unsafe Frame Copy(IntPtr bgra, int width, int height, int stride)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        int rowBytes = checked(width * 4);
        if (width == 0 || height == 0) return Blank(width, height);
        if (bgra == IntPtr.Zero) throw new ArgumentNullException(nameof(bgra));
        // Negative native strides are supported; their pointer refers to the first logical row.
        if (Math.Abs((long)stride) < rowBytes) throw new ArgumentOutOfRangeException(nameof(stride));
        var pixels = new byte[checked(rowBytes * height)];
        var source = (byte*)bgra;
        fixed (byte* target = pixels)
            for (var y = 0; y < height; y++)
                Buffer.MemoryCopy(source + ((long)y * stride), target + ((long)y * rowBytes), rowBytes, rowBytes);
        return new Frame(pixels, width, height, rowBytes);
    }

    public Frame Crop(int x, int y, int width, int height)
    {
        x = Math.Clamp(x, 0, Width);
        y = Math.Clamp(y, 0, Height);
        width = Math.Clamp(width, 0, Width - x);
        height = Math.Clamp(height, 0, Height - y);
        var result = Blank(width, height);
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(Pixels, ((y + row) * Stride) + (x * 4), result.Pixels, row * result.Stride, width * 4);
        return result;
    }

    /// <summary>İki doğrusal (bilinear) büyütme; kısa satırların okunmasına yardım eder.</summary>
    public Frame Scaled(int factor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(factor);
        var result = Blank(checked(Width * factor), checked(Height * factor));
        if (result.Width == 0 || result.Height == 0) return result;
        // Horizontal coordinates are identical for every destination row.
        var columns = new (int Left, int Right, double Fraction)[result.Width];
        for (var tx = 0; tx < result.Width; tx++)
        {
            var sx = Math.Max(0, Math.Min(((tx + 0.5) / factor) - 0.5, Width - 1.0));
            int x0 = (int)sx;
            columns[tx] = (x0 * 4, Math.Min(x0 + 1, Width - 1) * 4, sx - x0);
        }
        for (var ty = 0; ty < result.Height; ty++)
        {
            var sy = Math.Min(((ty + 0.5) / factor) - 0.5, Height - 1.0);
            if (sy < 0) sy = 0;
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, Height - 1);
            var fy = sy - y0;
            int upperRow = y0 * Stride, lowerRow = y1 * Stride;
            int outputRow = ty * result.Stride;
            for (var tx = 0; tx < result.Width; tx++)
            {
                var (left, right, fx) = columns[tx];
                int upperLeft = upperRow + left, upperRight = upperRow + right;
                int lowerLeft = lowerRow + left, lowerRight = lowerRow + right;
                int output = outputRow + tx * 4;
                for (var c = 0; c < 4; c++)
                {
                    var top = Pixels[upperLeft + c] + ((Pixels[upperRight + c] - Pixels[upperLeft + c]) * fx);
                    var bottom = Pixels[lowerLeft + c] + ((Pixels[lowerRight + c] - Pixels[lowerLeft + c]) * fx);
                    result.Pixels[output + c] = (byte)Math.Round(top + ((bottom - top) * fy));
                }
            }
        }
        return result;
    }
}

/// <summary>Görüntüde altyazının arandığı bölge, kenarlara oranla (0–1, üstten ve soldan).</summary>
/// <summary>Yazı tanıma öncesi görüntü hazırlığı.</summary>
public static class TextImage
{
    /// <summary>Isolate pale magenta/pink lettering from the game image.
    /// White text and neutral/green backgrounds are excluded. Returns null
    /// when there is no candidate ink. Geometry remains unchanged.</summary>
    public static Frame? PinkTextOnly(Frame image)
    {
        var result = Frame.Blank(image.Width, image.Height);
        var hasInk = false;
        for (var y = 0; y < image.Height; y++)
            for (var x = 0; x < image.Width; x++)
            {
                int i = y * image.Stride + x * 4;
                int b = image.Pixels[i], g = image.Pixels[i + 1], r = image.Pixels[i + 2];
                // Pale pink has red and blue both above green, including
                // compressed/antialiased glyph edges. No timing setting.
                bool ink = r > 130 && b > 120 && r - g >= 8 && b - g >= 8;
                hasInk |= ink;
                byte value = ink ? (byte)0 : (byte)255;
                int o = y * result.Stride + x * 4;
                result.Pixels[o] = result.Pixels[o + 1] = result.Pixels[o + 2] = value;
                result.Pixels[o + 3] = 255;
            }
        return hasInk ? result : null;
    }

    /// <summary>
    /// Oyun altyazıları çoğunlukla koyu kenarlı ya da gölgeli beyaz yazıdır. Parlak zeminde (kum, gökyüzü) Windows'un
    /// yazı tanıması harfleri zeminden ayıramıyor ve "CESAREiVJütt'h" gibi okuyordu. Burada yakınında koyu piksel olan
    /// beyaza yakın pikseller siyah yazı, geri kalanı beyaz zemin olur; yazı tanıma en iyi bu biçimi okur.
    /// </summary>
    public static Frame WhiteTextOnly(Frame image, int radius = 5)
    {
        int width = image.Width, height = image.Height;
        // Rent the large temporary summed-area table. The returned frame still owns
        // its pixels; no pooled buffer crosses an async/capture boundary.
        int pitch = checked(width + 1);
        int length = checked(pitch * (height + 1));
        var result = Frame.Blank(width, height);
        var dark = System.Buffers.ArrayPool<int>.Shared.Rent(length);
        try
        {
            // Only the integral table's zero border needs initialization.
            // Every interior element is overwritten below.
            Array.Clear(dark, 0, pitch);
            for (var y = 0; y < height; y++)
            {
                int previousRow = y * pitch, nextRow = previousRow + pitch;
                dark[nextRow] = 0;
                var rowSum = 0;
                for (var x = 0; x < width; x++)
                {
                    var i = (y * image.Stride) + (x * 4);
                    int blue = image.Pixels[i], green = image.Pixels[i + 1], red = image.Pixels[i + 2];
                    int min = Math.Min(red, Math.Min(green, blue)), max = Math.Max(red, Math.Max(green, blue));
                    // Use the output pixel as the temporary brightness flag rather
                    // than allocating a separate width*height boolean array.
                    result.Pixels[y * result.Stride + x * 4] = (byte)(min >= 200 && max - min <= 45 ? 1 : 0);
                    rowSum += (red * 3 + green * 6 + blue) / 10 < 110 ? 1 : 0;
                    dark[nextRow + x + 1] = dark[previousRow + x + 1] + rowSum;
                }
            }
            for (var y = 0; y < height; y++)
            {
                int top = Math.Max(0, y - radius) * pitch, bottom = Math.Min(height, y + radius + 1) * pitch;
                for (var x = 0; x < width; x++)
                {
                    var o = y * result.Stride + x * 4;
                    var text = false;
                    if (result.Pixels[o] != 0)
                    {
                        int left = Math.Max(0, x - radius), right = Math.Min(width, x + radius + 1);
                        var darkCount = dark[bottom + right] - dark[top + right] - dark[bottom + left] + dark[top + left];
                        text = darkCount > 0;
                    }
                    var value = (byte)(text ? 0 : 255);
                    result.Pixels[o] = result.Pixels[o + 1] = result.Pixels[o + 2] = value;
                    result.Pixels[o + 3] = 255;
                }
            }
        }
        finally { System.Buffers.ArrayPool<int>.Shared.Return(dark); }
        return result;
    }
}

public sealed record CropRegion(double Top = 0.62, double Bottom = 0.97, double Left = 0.14, double Right = 0.86);

public static class RegionCropper
{
    // Both the OCR crop and the allocation-free sampling path must use identical
    // integer bounds; even a one-pixel rounding difference changes reuse decisions.
    private static (int X, int Y, int Width, int Height) Bounds(Frame image, CropRegion region)
    {
        // Same outward rounding as the previous Crop implementation.
        var left = (int)Math.Floor(image.Width * region.Left);
        var top = (int)Math.Floor(image.Height * region.Top);
        var right = (int)Math.Ceiling(image.Width * region.Right);
        var bottom = (int)Math.Ceiling(image.Height * region.Bottom);
        var x = Math.Clamp(left, 0, image.Width);
        var y = Math.Clamp(top, 0, image.Height);
        var width = Math.Clamp(right - left, 0, image.Width - x);
        var height = Math.Clamp(bottom - top, 0, image.Height - y);
        return (x, y, width, height);
    }

    public static Frame Crop(Frame image, CropRegion region)
    {
        var (x, y, width, height) = Bounds(image, region);
        return image.Crop(x, y, width, height);
    }

    /// <summary>
    /// Samples the same 64 x 24 grayscale signature as Signature(Crop(image, region)),
    /// without allocating a cropped BGRA frame. Use before ReadScheduler.Plan;
    /// a full crop is only needed when the scheduler actually requests OCR.
    /// </summary>
    public static byte[] Signature(Frame image, CropRegion region)
    {
        const int width = ReadScheduler.SignatureWidth, height = ReadScheduler.SignatureHeight;
        var samples = new byte[width * height];
        var (left, top, cropWidth, cropHeight) = Bounds(image, region);
        if (cropWidth == 0 || cropHeight == 0) return samples;
        for (var y = 0; y < height; y++)
        {
            var row = (top + (y * cropHeight / height)) * image.Stride;
            for (var x = 0; x < width; x++)
            {
                var pixel = row + (left + (x * cropWidth / width)) * 4;
                samples[y * width + x] = (byte)((image.Pixels[pixel] + image.Pixels[pixel + 1] * 2 + image.Pixels[pixel + 2]) / 4);
            }
        }
        return samples;
    }

    /// <summary>Grayscale samples for an already-cropped frame.</summary>
    public static byte[] Signature(Frame image)
    {
        const int width = ReadScheduler.SignatureWidth, height = ReadScheduler.SignatureHeight;
        var samples = new byte[width * height];
        if (image.Width == 0 || image.Height == 0) return samples;
        for (var y = 0; y < height; y++)
        {
            var row = (y * image.Height / height) * image.Stride;
            for (var x = 0; x < width; x++)
            {
                var pixel = row + (x * image.Width / width) * 4;
                samples[y * width + x] = (byte)((image.Pixels[pixel] + image.Pixels[pixel + 1] * 2 + image.Pixels[pixel + 2]) / 4);
            }
        }
        return samples;
    }
}

/// <summary>Bir görüntüdeki yazıyı okur (Windows'ta Windows.Media.Ocr).</summary>
public interface ITextReader
{
    string Read(Frame image);
    /// <summary><paramref name="deep"/> false ise boş bölgede büyütülmüş okuma denenmez (işlemciyi çok daha az yorar).</summary>
    string Read(Frame image, bool deep) => Read(image);
    /// <summary>Satırlar ayrı ayrı ve görüntüdeki yerleriyle.</summary>
    Reading ReadLines(Frame image, bool deep) => Reading.FromText(Read(image, deep));
}

/// <summary>
/// OCR geniş bölgede "Go!" gibi kısa satırları sık sık hiç bulmaz. Bölgede yazı çıkmazsa
/// ortadaki şerit (altyazılar ortalıdır) ve bölgenin tamamı büyütülerek aynı anda yeniden okunur;
/// ikisi de yazı bulursa şeridinki seçilir. Aynı anda okumak, boş karede yeni satırı geç fark etmeyi önler.
/// </summary>
public static class ReadingFallback
{
    /// <summary>Satırsız eski biçim: bulunan yazı tek metin olarak döner.</summary>
    public static string FirstReading(Frame image, Func<Frame, string> recognize) =>
        FirstLines(image, frame => Reading.FromText(recognize(frame))).Text;

    public static Reading FirstLines(Frame image, Func<Frame, Reading> recognize, bool parallel = true)
    {
        if (image.Width <= 0 || image.Height <= 0) return Reading.Empty;
        var reading = recognize(image);
        if (reading.Lines.Count > 0) return reading;

        // Şeritte bulunan satırın yeri şeridin değil bölgenin tamamının oranlarıyla verilir.
        var (x, width) = CenterStrip(image, 0.4);
        var stripArea = new TextBox((double)x / image.Width, 0, (double)(x + width) / image.Width, 1);
        Func<Reading>[] fallbacks =
        [
            () => recognize(image.Crop(x, 0, width, image.Height).Scaled(2)).PlacedIn(stripArea),
            () => recognize(image.Scaled(2)),
        ];
        // Windows OCR uses one engine instance; avoid concurrent calls from this fallback.
        // Sequential mode also avoids allocating/upscaling the full crop if the strip succeeds.
        if (!parallel)
        {
            foreach (var fallback in fallbacks)
            {
                var candidate = fallback();
                if (candidate.Lines.Count > 0) return candidate;
            }
            return Reading.Empty;
        }
        var results = new Reading[fallbacks.Length];
        Parallel.For(0, fallbacks.Length, index => results[index] = fallbacks[index]());
        return results.FirstOrDefault(r => r.Lines.Count > 0) ?? Reading.Empty;
    }

    private static (int X, int Width) CenterStrip(Frame image, double widthFraction)
    {
        var width = image.Width * widthFraction;
        var left = (image.Width - width) / 2;
        var x = (int)Math.Floor(left);
        return (x, (int)Math.Ceiling(left + width) - x);
    }
}

