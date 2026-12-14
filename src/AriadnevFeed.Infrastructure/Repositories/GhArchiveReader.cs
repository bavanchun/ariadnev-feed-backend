using System.Globalization;
using System.IO.Compression;
using System.Net;
using AriadnevFeed.Application.Repositories;
using AriadnevFeed.Infrastructure.Outbound;
using Microsoft.Extensions.Options;

namespace AriadnevFeed.Infrastructure.Repositories;

/// <summary>Reads GH Archive's hourly files as a stream: no file is held in memory or written to disk.</summary>
internal sealed class GhArchiveReader(HttpClient httpClient, IOptions<RepositoriesOptions> options) : IArchiveReader
{
    public async Task ReadHourAsync(
        DateOnly day,
        int hour,
        Func<Stream, CancellationToken, Task> read,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentOutOfRangeException.ThrowIfNegative(hour);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(hour, 23);

        var settings = options.Value.Archive;
        var baseUrl = settings.BaseUrl.EndsWith('/') ? settings.BaseUrl : settings.BaseUrl + "/";
        var file = string.Create(CultureInfo.InvariantCulture, $"{day:yyyy-MM-dd}-{hour}.json.gz");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.FileTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(baseUrl, UriKind.Absolute), file));
            request.Headers.TryAddWithoutValidation("User-Agent", OutboundHttp.UserAgent);
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new ArchiveReadException($"GH Archive answered HTTP {(int)response.StatusCode} for {file}.");
            }

            var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bounded = new BoundedStream(body, settings.MaxFileBytes, file);
            var events = new GZipStream(bounded, CompressionMode.Decompress);
            await using (events.ConfigureAwait(false))
            {
                await read(events, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ArchiveReadException($"Reading {file} took too long.", exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or
                                          BlockedFeedAddressException)
        {
            throw new ArchiveReadException($"Reading {file} failed: {exception.GetType().Name}.", exception);
        }
    }

    /// <summary>Stops the download once more bytes have arrived than a file may hold.</summary>
    private sealed class BoundedStream(Stream inner, long limit, string file) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Counted(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Counted(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private int Counted(int read)
        {
            _read += read;
            return _read <= limit
                ? read
                : throw new ArchiveReadException($"{file} is larger than {limit} bytes.");
        }
    }
}
