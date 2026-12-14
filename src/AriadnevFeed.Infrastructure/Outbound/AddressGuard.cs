using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace AriadnevFeed.Infrastructure.Outbound;

public static class AddressGuard
{
    public static readonly TimeSpan ConnectionAttemptDelay = TimeSpan.FromMilliseconds(250);

    public static bool IsPublicAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            return IsPublicIPv4(address.MapToIPv4());
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicIPv4(address),
            AddressFamily.InterNetworkV6 => IsPublicIPv6(address),
            _ => false,
        };
    }

    public static IReadOnlyList<IPAddress> OrderForHappyEyeballs(IReadOnlyList<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        if (addresses.Count <= 1)
        {
            return addresses;
        }

        var firstFamily = addresses[0].AddressFamily;
        var primary = new List<IPAddress>(addresses.Count);
        var alternate = new List<IPAddress>(addresses.Count);
        foreach (var address in addresses)
        {
            if (address.AddressFamily == firstFamily)
            {
                primary.Add(address);
            }
            else
            {
                alternate.Add(address);
            }
        }

        var ordered = new List<IPAddress>(addresses.Count);
        var maxCount = Math.Max(primary.Count, alternate.Count);
        for (var i = 0; i < maxCount; i++)
        {
            if (i < primary.Count)
            {
                ordered.Add(primary[i]);
            }

            if (i < alternate.Count)
            {
                ordered.Add(alternate[i]);
            }
        }

        return ordered;
    }

    public static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        bool allowPrivateAddresses,
        CancellationToken cancellationToken)
    {
        var addresses = await ResolveAddressesAsync(context, cancellationToken).ConfigureAwait(false);
        return await ConnectToAddressesAsync(
            addresses,
            context.DnsEndPoint.Port,
            allowPrivateAddresses,
            ConnectionAttemptDelay,
            DialTcpAsync,
            cancellationToken).ConfigureAwait(false);
    }

    public static ValueTask<Stream> ConnectToAddressesAsync(
        IReadOnlyList<IPAddress> addresses,
        int port,
        bool allowPrivateAddresses,
        TimeSpan attemptDelay,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connector,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentNullException.ThrowIfNull(connector);
        if (addresses.Count == 0)
        {
            throw new BlockedFeedAddressException("Outbound host resolved to no network addresses.");
        }

        if (!allowPrivateAddresses)
        {
            EnsureAllPublic(addresses);
        }

        var ordered = OrderForHappyEyeballs(addresses);
        return ConnectFirstReachableAsync(ordered, port, attemptDelay, connector, cancellationToken);
    }

    private static async Task<IPAddress[]> ResolveAddressesAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        if (IPAddress.TryParse(host, out var literalAddress))
        {
            return [literalAddress];
        }

        return await Dns.GetHostAddressesAsync(host, context.DnsEndPoint.AddressFamily, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void EnsureAllPublic(IReadOnlyList<IPAddress> addresses)
    {
        foreach (var candidate in addresses)
        {
            if (!IsPublicAddress(candidate))
            {
                throw new BlockedFeedAddressException("Refused outbound connection to a non-public network address.");
            }
        }
    }

    private static async ValueTask<Stream> ConnectFirstReachableAsync(
        IReadOnlyList<IPAddress> ordered,
        int port,
        TimeSpan attemptDelay,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connector,
        CancellationToken cancellationToken)
    {
        if (ordered.Count == 1)
        {
            return await connector(ordered[0], port, cancellationToken).ConfigureAwait(false);
        }

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var inFlight = new List<Task<AttemptResult>>(ordered.Count);
        Stream? winner = null;
        Exception? lastFailure = null;

        try
        {
            var nextIndex = 0;
            inFlight.Add(RunAttemptAsync(ordered[nextIndex++], port, connector, raceCts.Token));

            while (inFlight.Count > 0)
            {
                var completedIndex = await WaitNextCompletionOrStaggerAsync(
                    inFlight, nextIndex < ordered.Count, attemptDelay, raceCts.Token).ConfigureAwait(false);
                if (completedIndex < 0)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    inFlight.Add(RunAttemptAsync(ordered[nextIndex++], port, connector, raceCts.Token));
                    continue;
                }

                var completed = inFlight[completedIndex];
                inFlight.RemoveAt(completedIndex);
                var outcome = await completed.ConfigureAwait(false);
                if (outcome.Stream is not null)
                {
                    winner = outcome.Stream;
                    await raceCts.CancelAsync().ConfigureAwait(false);
                    break;
                }

                lastFailure = outcome.Error;
                if (inFlight.Count == 0 && nextIndex < ordered.Count && !cancellationToken.IsCancellationRequested)
                {
                    inFlight.Add(RunAttemptAsync(ordered[nextIndex++], port, connector, raceCts.Token));
                }
            }
        }
        finally
        {
            await DrainAndDisposeLosersAsync(raceCts, inFlight).ConfigureAwait(false);
        }

        if (winner is not null)
        {
            return winner;
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw lastFailure ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static async Task<int> WaitNextCompletionOrStaggerAsync(
        List<Task<AttemptResult>> inFlight,
        bool hasMoreAddresses,
        TimeSpan attemptDelay,
        CancellationToken raceToken)
    {
        if (!hasMoreAddresses)
        {
            var done = await Task.WhenAny(inFlight).ConfigureAwait(false);
            return inFlight.IndexOf(done);
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(raceToken);
        var delayTask = Task.Delay(attemptDelay, delayCts.Token);
        var waiters = new Task[inFlight.Count + 1];
        for (var i = 0; i < inFlight.Count; i++)
        {
            waiters[i] = inFlight[i];
        }

        waiters[inFlight.Count] = delayTask;
        var finished = await Task.WhenAny(waiters).ConfigureAwait(false);
        await delayCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await delayTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stagger delay canceled because a connection attempt finished first.
        }

        return ReferenceEquals(finished, delayTask) ? -1 : Array.IndexOf(waiters, finished);
    }

    private static async Task DrainAndDisposeLosersAsync(
        CancellationTokenSource raceCts,
        List<Task<AttemptResult>> inFlight)
    {
        await raceCts.CancelAsync().ConfigureAwait(false);
        if (inFlight.Count == 0)
        {
            return;
        }

        var remaining = await Task.WhenAll(inFlight).ConfigureAwait(false);
        foreach (var result in remaining)
        {
            if (result.Stream is not null)
            {
                await result.Stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<AttemptResult> RunAttemptAsync(
        IPAddress address,
        int port,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connector,
        CancellationToken raceToken)
    {
        try
        {
            var stream = await connector(address, port, raceToken).ConfigureAwait(false);
            return new AttemptResult(stream, Error: null);
        }
        catch (Exception exception)
        {
            return new AttemptResult(Stream: null, Error: exception);
        }
    }

    private static async ValueTask<Stream> DialTcpAsync(
        IPAddress address,
        int port,
        CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsPublicIPv4(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out var written) || written != 4)
        {
            return false;
        }

        var b0 = bytes[0];
        var b1 = bytes[1];
        var b2 = bytes[2];

        return b0 is not (0 or 10 or 127) &&
               b0 < 224 &&
               !(b0 == 100 && (b1 & 0xC0) == 64) &&
               !(b0 == 169 && b1 == 254) &&
               !(b0 == 172 && b1 is >= 16 and <= 31) &&
               !(b0 == 192 && ((b1 == 0 && b2 is 0 or 2) || (b1 == 88 && b2 == 99) || b1 == 168)) &&
               !(b0 == 198 && (b1 is 18 or 19 || (b1 == 51 && b2 == 100))) &&
               !(b0 == 203 && b1 == 0 && b2 == 113);
    }

    private static bool IsPublicIPv6(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) ||
            address.IsIPv6LinkLocal ||
            address.IsIPv6SiteLocal ||
            address.IsIPv6UniqueLocal ||
            address.IsIPv6Multicast ||
            address.IsIPv6Teredo)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var written) || written != 16)
        {
            return false;
        }

        if (IsReservedIPv6Prefix(bytes))
        {
            return false;
        }

        return CheckEmbeddedIPv4Prefixes(bytes);
    }

    private static bool IsReservedIPv6Prefix(ReadOnlySpan<byte> bytes) =>
        IsZeroPrefix(bytes[..12]) ||
        (bytes[0] & 0xFE) == 0xFC ||
        (bytes[0] == 0xFE && (bytes[1] & 0x80) == 0x80) ||
        bytes[0] == 0xFF ||
        (bytes[0] == 0x01 && bytes[1] == 0x00 && IsZeroPrefix(bytes[2..8])) ||
        (bytes[0] == 0x20 && bytes[1] == 0x01 &&
         ((bytes[2] == 0x0D && bytes[3] == 0xB8) || (bytes[2] == 0x00 && bytes[3] == 0x00)));

    private static bool CheckEmbeddedIPv4Prefixes(ReadOnlySpan<byte> bytes)
    {
        // 6to4 (2002::/16)
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
        {
            return IsPublicIPv4(new IPAddress(bytes[2..6]));
        }

        // NAT64 well-known (64:ff9b::/96) and local-use (64:ff9b:1::/48)
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B)
        {
            if (bytes[4] == 0x00 && bytes[5] == 0x01)
            {
                return false;
            }

            if (IsZeroPrefix(bytes[4..12]))
            {
                return IsPublicIPv4(new IPAddress(bytes[12..16]));
            }
        }

        return true;
    }

    private static bool IsZeroPrefix(ReadOnlySpan<byte> span)
    {
        foreach (var value in span)
        {
            if (value != 0)
            {
                return false;
            }
        }

        return true;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct AttemptResult(Stream? Stream, Exception? Error);
}
