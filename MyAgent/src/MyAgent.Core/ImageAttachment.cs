namespace MyAgent.Core;

public sealed record ImageAttachmentRef(
    string Id,
    string MediaType,
    int Bytes,
    int Width,
    int Height,
    string? Name = null);

public interface IImageAttachmentResolver
{
    Task<byte[]> ResolveAsync(ImageAttachmentRef reference, CancellationToken cancellationToken = default);
}
