using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Siphon.Services.Vpn
{
    // Runs one "wireproxy" per WireGuard .conf that is in use. wireproxy is a userspace WireGuard client
    // that exposes the tunnel as a local SOCKS5 port, so no NET_ADMIN or TUN device is needed.
    public class WireGuardProcesses
    {
        private record Instance(Process Process, int Port, string ConfigFile, Handshake Handshake);

        private class Handshake
        {
            public volatile bool Sent;
            public volatile bool Answered;
        }

        private readonly ILogger _logger;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<string, Instance> _instances = new();
        private int _nextPort = 25344;

        public WireGuardProcesses(ILogger logger) => _logger = logger;

        public async Task<int> EnsureStartedAsync(VpnProfile profile, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (_instances.TryGetValue(profile.Id, out var existing))
                {
                    if (!existing.Process.HasExited) return existing.Port;
                    Remove(profile.Id);
                }

                int port = _nextPort++;

                // Holds only the path to your .conf, never the keys themselves
                string configFile = Path.Combine(Path.GetTempPath(), $"wireproxy-{port}.conf");
                await File.WriteAllTextAsync(configFile,
                    $"WGConfig = {profile.ConfPath}\n\n[Socks5]\nBindAddress = 127.0.0.1:{port}\n", ct);

                var psi = new ProcessStartInfo("wireproxy")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(configFile);

                var recent = new Queue<string>();
                var handshake = new Handshake();
                void Keep(string? line)
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    if (line.Contains("Sending handshake initiation")) handshake.Sent = true;
                    if (line.Contains("Received handshake response")) handshake.Answered = true;
                    if (line.Contains("key", StringComparison.OrdinalIgnoreCase)) line = "(line hidden: mentions a key)";
                    lock (recent) { recent.Enqueue(line); if (recent.Count > 8) recent.Dequeue(); }
                }

                var process = new Process { StartInfo = psi };
                process.OutputDataReceived += (s, e) => Keep(e.Data);
                process.ErrorDataReceived += (s, e) => Keep(e.Data);
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                _instances[profile.Id] = new Instance(process, port, configFile, handshake);

                // Wait for its SOCKS port to open
                for (int i = 0; i < 50; i++)
                {
                    if (process.HasExited) break;
                    try
                    {
                        using var probe = new TcpClient();
                        await probe.ConnectAsync(IPAddress.Loopback, port, ct);
                        _logger.LogInformation("WireGuard tunnel started for {Profile} on port {Port}", profile.Id, port);
                        return port;
                    }
                    catch (SocketException) { await Task.Delay(100, ct); }
                }

                string detail;
                lock (recent) detail = string.Join(" | ", recent);
                Remove(profile.Id);
                throw new IOException($"wireproxy did not start for {profile.Id}. {detail}");
            }
            finally
            {
                _gate.Release();
            }
        }

        // True when the tunnel tried to connect and the server stayed silent
        public bool NeverAnswered(string profileId) =>
            _instances.TryGetValue(profileId, out var i) && i.Handshake.Sent && !i.Handshake.Answered;

        public async Task StopAsync(string profileId)
        {
            await _gate.WaitAsync();
            try { Remove(profileId); }
            finally { _gate.Release(); }
        }

        // Stops tunnels nothing points at any more (and that have no open connections)
        public async Task PruneAsync(Func<string, bool> isSelected, Func<int, bool> isBusy)
        {
            await _gate.WaitAsync();
            try
            {
                var idle = _instances.Where(x => !isSelected(x.Key) && !isBusy(x.Value.Port)).Select(x => x.Key).ToList();
                foreach (var id in idle) Remove(id);
            }
            finally { _gate.Release(); }
        }

        public void StopAll()
        {
            foreach (var id in _instances.Keys.ToList()) Remove(id);
        }

        private void Remove(string profileId)
        {
            if (!_instances.Remove(profileId, out var instance)) return;
            try { if (!instance.Process.HasExited) instance.Process.Kill(true); } catch { }
            instance.Process.Dispose();
            try { File.Delete(instance.ConfigFile); } catch { }
        }
    }
}
