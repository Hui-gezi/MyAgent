using System.IO;
using MyAgent.Core;

namespace MyAgent.Llm;

internal static class ImageRequestHelper
{
    private const int MaxImages = 20;
    private const int MaxImageBytes = 4 * 1024 * 1024;
    private const int MaxTotalBytes = 20 * 1024 * 1024;

    public static async Task<IReadOnlyDictionary<string, byte[]>> ResolveAsync(
        LlmRequest request,
        CancellationToken cancellationToken)
    {
        var images = request.Messages
            .SelectMany(message => message.Blocks.OfType<ImageBlock>())
            .ToList();
        if (images.Count == 0) return new Dictionary<string, byte[]>();
        if (images.Count > MaxImages)
            throw new LlmException(LlmErrorCodes.InvalidRequest, $"单次请求最多发送 {MaxImages} 张图片。");
        if (request.ImageAttachments is null)
            throw new LlmException(LlmErrorCodes.InvalidRequest, "当前运行环境没有配置图片附件服务。");

        var resolved = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long total = 0;
        foreach (var image in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (image.Image.MediaType is not ("image/png" or "image/jpeg"))
                throw new LlmException(LlmErrorCodes.InvalidRequest, "图片附件格式无效。");
            if (!resolved.TryGetValue(image.Image.Id, out var bytes))
            {
                try
                {
                    bytes = await request.ImageAttachments.ResolveAsync(image.Image, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new LlmException(LlmErrorCodes.InvalidRequest, "图片附件已丢失或无法读取，请重新发送。", ex);
                }
                if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
                    throw new LlmException(LlmErrorCodes.InvalidRequest, "单张图片压缩后不能超过 4MB。");
                resolved[image.Image.Id] = bytes;
            }
            total += bytes.Length;
            if (total > MaxTotalBytes)
                throw new LlmException(LlmErrorCodes.InvalidRequest, "单次请求的图片总大小不能超过 20MB。");
        }
        return resolved;
    }
}
