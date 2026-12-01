using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyAgent.Desktop;

internal sealed record NormalizedImage(byte[] Bytes, string MediaType, int Width, int Height);

internal static class ImageNormalizer
{
    private const int MaxSourceBytes = 20 * 1024 * 1024;
    private const int MaxSourcePixels = 40_000_000;
    private const int MaxEdge = 1600;
    private const int MaxPixels = 3_000_000;
    private const int MaxOutputBytes = 4 * 1024 * 1024;

    public static NormalizedImage FromFile(byte[] source)
    {
        if (source.Length == 0 || source.Length > MaxSourceBytes)
            throw new InvalidDataException("图片大小不能超过 20MB。");
        using var stream = new MemoryStream(source, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (!IsSupported(source))
            throw new InvalidDataException("仅支持 PNG、JPEG、GIF 或 BMP 图片。");
        var frame = decoder.Frames[0];
        return Normalize(frame);
    }

    public static NormalizedImage FromClipboard(BitmapSource source) => Normalize(source);

    private static NormalizedImage Normalize(BitmapSource source)
    {
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0 ||
            (long)source.PixelWidth * source.PixelHeight > MaxSourcePixels)
            throw new InvalidDataException("图片尺寸超出限制。");

        var scale = Math.Min(1, Math.Min(
            (double)MaxEdge / source.PixelWidth,
            (double)MaxEdge / source.PixelHeight));
        var pixelScale = Math.Sqrt((double)MaxPixels / ((long)source.PixelWidth * source.PixelHeight));
        scale = Math.Min(scale, pixelScale);
        var width = Math.Max(1, (int)Math.Round(source.PixelWidth * scale));
        var height = Math.Max(1, (int)Math.Round(source.PixelHeight * scale));
        var bitmap = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        RenderOptions.SetBitmapScalingMode(bitmap, BitmapScalingMode.HighQuality);
        bitmap.Freeze();

        var hasAlpha = HasAlpha(bitmap.Format) || HasAlpha(source.Format);
        var mediaType = hasAlpha || source.Format == PixelFormats.Indexed8 ? "image/png" : "image/jpeg";
        var bytes = Encode(bitmap, mediaType);
        if (bytes.Length > MaxOutputBytes && mediaType == "image/jpeg")
        {
            mediaType = "image/jpeg";
            bytes = Encode(bitmap, mediaType, 60);
        }
        if (bytes.Length > MaxOutputBytes)
            throw new InvalidDataException("图片压缩后仍超过 4MB，请裁剪或缩小后重试。");

        return new NormalizedImage(bytes, mediaType, width, height);
    }

    private static bool IsSupported(byte[] source) =>
        (source.Length >= 8 && source[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) ||
        (source.Length >= 3 && source[0] == 0xFF && source[1] == 0xD8 && source[2] == 0xFF) ||
        (source.Length >= 6 && ((source[0] == 'G' && source[1] == 'I' && source[2] == 'F' && source[3] == '8' && source[4] == '7' && source[5] == 'a') ||
                              (source[0] == 'G' && source[1] == 'I' && source[2] == 'F' && source[3] == '8' && source[4] == '9' && source[5] == 'a'))) ||
        (source.Length >= 2 && source[0] == 'B' && source[1] == 'M');

    private static bool HasAlpha(PixelFormat format) =>
        format == PixelFormats.Bgra32 || format == PixelFormats.Pbgra32 ||
        format == PixelFormats.Indexed1 || format == PixelFormats.Indexed2 ||
        format == PixelFormats.Indexed4 || format == PixelFormats.Indexed8;

    private static byte[] Encode(BitmapSource bitmap, string mediaType, int quality = 85)
    {
        BitmapEncoder encoder = mediaType == "image/png"
            ? new PngBitmapEncoder()
            : new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
