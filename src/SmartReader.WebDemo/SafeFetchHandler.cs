using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SmartReader.WebDemo
{
    /// <summary>
    /// Creates the HTTP handler used by the SmartReader library in this demo.
    /// It only allows connections to public IP addresses (checked at connection
    /// time, so redirects and DNS results are all validated) and bounds each
    /// request's duration and response size.
    /// </summary>
    public static class SafeFetchHandler
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(20);
        private const long MaxResponseBytes = 5 * 1024 * 1024;

        public static HttpMessageHandler Create()
        {
            var socketsHandler = new SocketsHttpHandler
            {
                MaxAutomaticRedirections = 5,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                ConnectCallback = ConnectToPublicIpAsync
            };

            return new LimitsHandler(socketsHandler);
        }

        private static async ValueTask<Stream> ConnectToPublicIpAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);

            if (addresses.Length == 0)
                throw new HttpRequestException($"Could not resolve host '{context.DnsEndPoint.Host}'.");

            // the request is refused if ANY resolved address is non-public, so a
            // host name cannot mix a public IP with an internal one
            foreach (var address in addresses)
            {
                if (!IsPublicIp(address))
                    throw new HttpRequestException("The requested host is not allowed.");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            return new NetworkStream(socket, ownsSocket: true);
        }

        private static bool IsPublicIp(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (IPAddress.IsLoopback(address))
                return false;

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal
                    || address.IsIPv6UniqueLocal || address.IsIPv6Multicast || address.IsIPv6Teredo)
                    return false;

                var bytes = address.GetAddressBytes();

                // 64:ff9b::/96 (NAT64) and 64:ff9b:1::/48 embed an IPv4 address
                // in the last 32 bits; 2002::/16 (6to4) embeds it in bytes 2..5
                if (IsNat64Prefix(bytes) || Is6to4Prefix(bytes))
                    return IsPublicIp(new IPAddress(new ReadOnlySpan<byte>(bytes, IsNat64Prefix(bytes) ? 12 : 2, 4)));

                return true;
            }

            var b = address.GetAddressBytes();
            return b[0] switch
            {
                0 => false,                                    // 0.0.0.0/8 "this network"
                10 => false,                                   // 10.0.0.0/8 private
                127 => false,                                  // 127.0.0.0/8 loopback
                >= 224 => false,                               // multicast, reserved, broadcast
                100 when b[1] >= 64 && b[1] <= 127 => false,   // 100.64.0.0/10 CGNAT
                169 when b[1] == 254 => false,                 // 169.254.0.0/16 link-local/cloud metadata
                172 when b[1] >= 16 && b[1] <= 31 => false,    // 172.16.0.0/12 private
                192 when b[1] == 168 => false,                 // 192.168.0.0/16 private
                192 when b[1] == 0 && b[2] == 0 => false,      // 192.0.0.0/24
                198 when b[1] == 18 || b[1] == 19 => false,    // 198.18.0.0/15 benchmarking
                _ => true
            };
        }

        private static bool IsNat64Prefix(byte[] bytes) =>
            bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b
            && ((bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0
                 && bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
                || (bytes[4] == 0 && bytes[5] == 0x01));

        private static bool Is6to4Prefix(byte[] bytes) => bytes[0] == 0x20 && bytes[1] == 0x02;

        private sealed class LimitsHandler : DelegatingHandler
        {
            public LimitsHandler(HttpMessageHandler innerHandler) : base(innerHandler) { }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(RequestTimeout);

                var response = await base.SendAsync(request, cts.Token).ConfigureAwait(false);
                response.Content = new SizeLimitedContent(response.Content);
                return response;
            }
        }

        private sealed class SizeLimitedContent : HttpContent
        {
            private readonly HttpContent _inner;

            public SizeLimitedContent(HttpContent inner)
            {
                _inner = inner;
                foreach (var header in inner.Headers)
                    Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
                SerializeToStreamAsync(stream, context, CancellationToken.None);

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken cancellationToken)
            {
                if (_inner.Headers.ContentLength > MaxResponseBytes)
                    throw new HttpRequestException("Response body exceeds the allowed size limit.");

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(BodyTimeout);

                await _inner.CopyToAsync(new LimitedStream(stream), cts.Token).ConfigureAwait(false);
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();

                base.Dispose(disposing);
            }
        }

        private sealed class LimitedStream : Stream
        {
            private readonly Stream _inner;
            private long _written;

            public LimitedStream(Stream inner)
            {
                _inner = inner;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => _written;
                set => throw new NotSupportedException();
            }

            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            private void CheckLimit(int count)
            {
                if (_written + count > MaxResponseBytes)
                    throw new HttpRequestException("Response body exceeds the allowed size limit.");
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                CheckLimit(count);
                _inner.Write(buffer, offset, count);
                _written += count;
            }

            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                CheckLimit(count);
                await _inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
                _written += count;
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                CheckLimit(buffer.Length);
                await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                _written += buffer.Length;
            }
        }
    }
}
