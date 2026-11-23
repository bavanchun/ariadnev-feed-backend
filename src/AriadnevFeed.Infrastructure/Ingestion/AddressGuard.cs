using System.Net;
using System.Net.Sockets;

namespace AriadnevFeed.Infrastructure.Ingestion;

public static class AddressGuard
{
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

    public static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        bool allowPrivateAddresses,
        CancellationToken cancellationToken)
    {
        var addresses = await ResolveAddressesAsync(context, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new BlockedFeedAddressException("Feed host resolved to no network addresses.");
        }

        if (!allowPrivateAddresses)
        {
            EnsureAllPublic(addresses);
        }

        return await ConnectFirstReachableAsync(addresses, context.DnsEndPoint.Port, cancellationToken)
            .ConfigureAwait(false);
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

    private static void EnsureAllPublic(IPAddress[] addresses)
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
        IPAddress[] addresses,
        int port,
        CancellationToken cancellationToken)
    {
        Exception? lastFailure = null;
        foreach (var address in addresses)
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
            catch (Exception exception) when (exception is SocketException or OperationCanceledException)
            {
                socket.Dispose();
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                lastFailure = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw lastFailure ?? new SocketException((int)SocketError.HostUnreachable);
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
               !(b0 == 192 && ((b1 == 0 && b2 is 0 or 2) || b1 == 168)) &&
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
}
