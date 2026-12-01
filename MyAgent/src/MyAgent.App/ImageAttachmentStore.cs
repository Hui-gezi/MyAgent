using System.Security.Cryptography;
using MyAgent.Core;

namespace MyAgent.App;

public sealed class ImageAttachmentStore(string dataHome) : IImageAttachmentResolver
{
    public const int MaxImageBytes = 8 * 1024 * 1024;
    public const int MaxImagePixels = 8_000_000;

    private readonly string _root = Path.Combine(dataHome, "attachments", "v1");

    public ImageAttachmentRef Save(byte[] bytes, string mediaType, int width, int height, string? name)
    {
        if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
            throw new InvalidDataException($"图片大小必须在 1 字节到 {MaxImageBytes / 1024 / 1024}MB 之间。");
        if (mediaType is not ("image/png" or "image/jpeg"))
            throw new InvalidDataException("仅支持 PNG 或 JPEG 图片。");
        if (width <= 0 || height <= 0 || (long)width * height > MaxImagePixels)
            throw new InvalidDataException("图片尺寸超出限制。");

        var id = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var path = PathFor(id);
        if (!File.Exists(path)) AtomicFile.WriteAllBytes(path, bytes);
        else if (new FileInfo(path).Length != bytes.Length)
            throw new InvalidDataException("图片附件缓存损坏，请重新选择图片。");

        return new ImageAttachmentRef(
            id,
            mediaType,
            bytes.Length,
            width,
            height,
            string.IsNullOrWhiteSpace(name) ? null : name.Trim()[..Math.Min(name.Trim().Length, 128)]);
    }

    public string GetPath(ImageAttachmentRef reference)
    {
        var path = PathFor(reference.Id);
        if (!File.Exists(path)) throw new FileNotFoundException("图片附件已丢失，请重新发送。", path);
        return path;
    }

    public byte[] Read(ImageAttachmentRef reference)
    {
        var path = GetPath(reference);
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length != reference.Bytes)
            throw new InvalidDataException("图片附件缓存损坏，请重新发送。");
        return bytes;
    }

    public Task<byte[]> ResolveAsync(ImageAttachmentRef reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(Read(reference));

    private string PathFor(string id)
    {
        if (id.Length != 64 || id.Any(c => !char.IsAsciiHexDigit(c)))
            throw new InvalidDataException("图片附件引用无效。");
        return Path.Combine(_root, "objects", id[..2].ToLowerInvariant(), id.ToLowerInvariant());
    }
}
