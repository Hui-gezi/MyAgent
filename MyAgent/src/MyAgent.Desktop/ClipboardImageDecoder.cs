using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyAgent.Desktop;

internal static class ClipboardImageDecoder
{
    private const int MaxPixels = 40_000_000;

    public static BitmapSource FromDib(byte[] dib)
    {
        if (dib.Length < 40) throw new InvalidDataException("DIB 图片数据不完整。");
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4));
        var width = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4, 4));
        var height = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8, 4));
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(12, 2));
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14, 2));
        var compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16, 4));
        if (headerSize < 40 || headerSize > dib.Length || width <= 0 || height == 0 || planes != 1)
            throw new InvalidDataException("DIB 图片头无效。");
        if ((long)width * Math.Abs((long)height) > MaxPixels)
            throw new InvalidDataException("DIB 图片尺寸超出限制。");
        if (bitCount is not (24 or 32) || compression is not (0 or 3))
            throw new InvalidDataException("仅支持 24 位或 32 位 DIB 图片。");

        var pixelOffset = headerSize;
        uint redMask = 0x00FF0000;
        uint greenMask = 0x0000FF00;
        uint blueMask = 0x000000FF;
        uint alphaMask = 0xFF000000;
        if (compression == 3)
        {
            if (headerSize >= 52)
            {
                redMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(40, 4));
                greenMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(44, 4));
                blueMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(48, 4));
                if (headerSize >= 56)
                    alphaMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(52, 4));
            }
            else
            {
                if (dib.Length < 52) throw new InvalidDataException("DIB 颜色掩码缺失。");
                redMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(40, 4));
                greenMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(44, 4));
                blueMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(48, 4));
                pixelOffset += 12;
            }
        }

        var strideValue = (((long)width * bitCount + 31) / 32) * 4;
        if (strideValue > int.MaxValue) throw new InvalidDataException("DIB 图片行宽超出限制。");
        var stride = (int)strideValue;
        var pixelHeight = Math.Abs(height);
        if (pixelOffset < 0 || stride <= 0 || pixelOffset + (long)stride * pixelHeight > dib.Length)
            throw new InvalidDataException("DIB 像素数据不完整。");

        var pixels = new byte[width * pixelHeight * 4];
        var topDown = height < 0;
        for (var y = 0; y < pixelHeight; y++)
        {
            var sourceY = topDown ? y : pixelHeight - y - 1;
            var sourceRow = pixelOffset + sourceY * stride;
            var destinationRow = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var source = sourceRow + x * (bitCount / 8);
                var destination = destinationRow + x * 4;
                byte blue, green, red, alpha;
                if (bitCount == 24 || compression == 0)
                {
                    blue = dib[source];
                    green = dib[source + 1];
                    red = dib[source + 2];
                    alpha = bitCount == 32 && dib[source + 3] != 0 ? dib[source + 3] : (byte)255;
                }
                else
                {
                    var value = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(source, 4));
                    red = ExtractChannel(value, redMask);
                    green = ExtractChannel(value, greenMask);
                    blue = ExtractChannel(value, blueMask);
                    alpha = alphaMask == 0 ? (byte)255 : ExtractChannel(value, alphaMask);
                    if (alpha == 0) alpha = 255;
                }
                pixels[destination] = blue;
                pixels[destination + 1] = green;
                pixels[destination + 2] = red;
                pixels[destination + 3] = alpha;
            }
        }

        var bitmap = BitmapSource.Create(width, pixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte ExtractChannel(uint value, uint mask)
    {
        if (mask == 0) return 0;
        var shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
        var maximum = mask >> shift;
        var channel = (value & mask) >> shift;
        return (byte)(channel * 255 / maximum);
    }
}
