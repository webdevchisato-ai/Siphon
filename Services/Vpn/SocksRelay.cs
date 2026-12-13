using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Siphon.Services.Vpn
{
    // A tiny local SOCKS5 server. Clients always talk to the same port; where their traffic goes is
    // decided per connection by 'resolve', so switching VPN needs no changes in the callers.
    // It never connects to a destination directly: no usable upstream means the request fails.
    public class SocksRelay
    {
        private readonly int _port;
        private readonly Func<CancellationToken, Task<VpnUpstream?>> _resolve;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<int, int> _active = new();
        private TcpListener? _listener;

        public SocksRelay(int port, Func<CancellationToken, Task<VpnUpstream?>> resolve, ILogger logger)
        {
            _port = port;
            _resolve = resolve;
            _logger = logger;
        }

        // Open connections going to a given upstream port
        public int ActiveConnections(int upstreamPort) => _active.TryGetValue(upstreamPort, out var n) ? n : 0;

        public void Start()
        {
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
            _ = AcceptLoop();
            _logger.LogInformation("VPN relay listening on 127.0.0.1:{Port}", _port);
        }

        public void Stop()
        {
            _stop.Cancel();
            _listener?.Stop();
        }

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener!.AcceptTcpClientAsync(_stop.Token);
                    _ = Handle(client);
                }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (Exception ex)
                {
                    _logger.LogWarning("VPN relay {Port} accept failed: {Error}", _port, ex.Message);
                    await Task.Delay(500);
                }
            }
        }

        private async Task Handle(TcpClient client)
        {
            using var _ = client;
            var upstream = new TcpClient();
            try
            {
                var down = client.GetStream();
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(30));
                var ct = handshake.Token;

                // Greeting from the client: version, method count, methods. We accept "no auth".
                var head = await Read(down, 2, ct);
                if (head[0] != 5) return;
                await Read(down, head[1], ct);
                await down.WriteAsync(new byte[] { 5, 0 }, ct);

                var request = await ReadRequest(down, ct);

                VpnUpstream? target = null;
                try
                {
                    target = await _resolve(ct);
                    if (target != null)
                    {
                        await upstream.ConnectAsync(target.Host, target.Port, ct);
                        await Authenticate(upstream.GetStream(), target, ct);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("VPN relay {Port}: upstream unavailable: {Error}", _port, ex.Message);
                    target = null;
                }

                if (target == null)
                {
                    // 0x01 = general failure
                    await down.WriteAsync(new byte[] { 5, 1, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
                    return;
                }

                // Pass the request on untouched (so hostnames are resolved by the VPN) and pipe both ways
                var up = upstream.GetStream();
                await up.WriteAsync(request, ct);

                _active.AddOrUpdate(target.Port, 1, (_, n) => n + 1);
                try
                {
                    await Task.WhenAll(
                        Pump(down, up, upstream.Client, client, upstream),
                        Pump(up, down, client.Client, client, upstream));
                }
                finally
                {
                    _active.AddOrUpdate(target.Port, 0, (_, n) => n - 1);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // Normal when either side drops the connection
            }
            catch (Exception ex)
            {
                _logger.LogWarning("VPN relay {Port}: {Error}", _port, ex.Message);
            }
            finally
            {
                upstream.Dispose();
            }
        }

        private async Task Pump(NetworkStream from, NetworkStream to, Socket toSocket, TcpClient a, TcpClient b)
        {
            try
            {
                await from.CopyToAsync(to, _stop.Token);
                toSocket.Shutdown(SocketShutdown.Send);
            }
            catch
            {
                a.Close();
                b.Close();
            }
        }

        private static async Task<byte[]> ReadRequest(NetworkStream stream, CancellationToken ct)
        {
            var head = await Read(stream, 4, ct); // ver, cmd, reserved, address type
            byte[] address = head[3] switch
            {
                1 => await Read(stream, 4, ct),
                4 => await Read(stream, 16, ct),
                3 => await ReadDomain(stream, ct),
                _ => throw new IOException("Unsupported SOCKS address type.")
            };
            var port = await Read(stream, 2, ct);
            return head.Concat(address).Concat(port).ToArray();
        }

        private static async Task<byte[]> ReadDomain(NetworkStream stream, CancellationToken ct)
        {
            var length = await Read(stream, 1, ct);
            var name = await Read(stream, length[0], ct);
            return length.Concat(name).ToArray();
        }

        private static async Task Authenticate(NetworkStream stream, VpnUpstream target, CancellationToken ct)
        {
            bool withPassword = !string.IsNullOrEmpty(target.Username);
            await stream.WriteAsync(withPassword ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 }, ct);

            var reply = await Read(stream, 2, ct);
            if (reply[1] == 0) return;
            if (reply[1] != 2 || !withPassword) throw new IOException("Upstream SOCKS5 refused our authentication method.");

            var user = Encoding.UTF8.GetBytes(target.Username!);
            var pass = Encoding.UTF8.GetBytes(target.Password ?? "");
            var message = new byte[] { 1, (byte)user.Length }.Concat(user).Append((byte)pass.Length).Concat(pass).ToArray();
            await stream.WriteAsync(message, ct);

            var result = await Read(stream, 2, ct);
            if (result[1] != 0) throw new IOException("Upstream SOCKS5 rejected the username or password.");
        }

        private static async Task<byte[]> Read(NetworkStream stream, int count, CancellationToken ct)
        {
            var buffer = new byte[count];
            await stream.ReadExactlyAsync(buffer, ct);
            return buffer;
        }
    }
}
