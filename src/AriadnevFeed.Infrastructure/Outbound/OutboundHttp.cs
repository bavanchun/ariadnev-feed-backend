namespace AriadnevFeed.Infrastructure.Outbound;

/// <summary>What every outbound client shares: how the product names itself and how much of an answer it reads.</summary>
public static class OutboundHttp
{
    private const int ReadBufferSize = 16 * 1024;

    public static string UserAgent { get; } =
        $"AriadnevFeed/{typeof(OutboundHttp).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"} (+https://feed.ariadnev.com)";

    /// <summary>The decompressed body, or <see langword="null"/> when it is larger than <paramref name="maxBytes"/>.</summary>
    public static async Task<MemoryStream?> ReadBoundedBodyAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var responseStream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (responseStream.ConfigureAwait(false))
        {
            var output = new MemoryStream();
            var buffer = new byte[ReadBufferSize];
            long totalRead = 0;

            try
            {
                while (true)
                {
                    var bytesRead = await responseStream
                        .ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                        .ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    totalRead += bytesRead;
                    if (totalRead > maxBytes)
                    {
                        await output.DisposeAsync().ConfigureAwait(false);
                        return null;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                }

                output.Position = 0;
                return output;
            }
            catch
            {
                await output.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }
}
