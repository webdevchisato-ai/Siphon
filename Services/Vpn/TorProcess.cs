using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Siphon.Services.Vpn
{
    // Runs the bundled Tor. It listens on an internal port; callers reach it through the relay on 9050.
    public class TorProcess
    {
        public const int SocksPort = 9150;
        private const int ControlPort = 9051;
        // Our own folder: the packaged /var/lib/tor belongs to another user, so Tor refuses it when run as root
        private const string DataDir = "/var/lib/tor-siphon";

        private readonly ILogger _logger;
        private readonly object _lock = new();
        private Process? _process;

        public TorProcess(ILogger logger) => _logger = logger;

        public async Task StartAsync()
        {
            await WriteConfig();
            Launch();
        }

        // Asks the running Tor for fresh circuits (normally a new exit IP). Takes about a second.
        // Tor only honours this once every 10 seconds. Open connections keep their old circuit.
        public async Task<bool> NewIdentityAsync() => await Control("SIGNAL NEWNYM") != null;

        // Waits until Tor is connected to the network and can carry traffic
        public async Task<bool> WaitForBootstrapAsync(TimeSpan timeout, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var reply = await Control("GETINFO status/bootstrap-phase");
                if (reply != null && reply.Contains("PROGRESS=100")) return true;
                await Task.Delay(500, ct);
            }
            return false;
        }

        // Last resort, for when Tor is stuck. The data directory is only wiped when asked,
        // because without it Tor has to download the whole network list again.
        public async Task RestartAsync(bool wipeData)
        {
            _logger.LogWarning("Restarting Tor...");
            Stop();
            await Task.Delay(2000);

            if (wipeData)
            {
                try
                {
                    if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true);
                }
                catch (Exception ex) { _logger.LogWarning("Could not clear the Tor data directory: {Error}", ex.Message); }
            }

            await StartAsync();
        }

        // One command on the local control port. Null if Tor didn't accept it.
        private async Task<string?> Control(string command)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, ControlPort, cts.Token);
                var stream = client.GetStream();

                await stream.WriteAsync(Encoding.ASCII.GetBytes($"AUTHENTICATE \"\"\r\n{command}\r\nQUIT\r\n"), cts.Token);

                using var reader = new StreamReader(stream, Encoding.ASCII);
                var reply = await reader.ReadToEndAsync(cts.Token);
                return reply.StartsWith("250") && !reply.Contains("\n5") ? reply : null;
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                return null;
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (_process != null && !_process.HasExited)
                {
                    try { _process.Kill(); _process.WaitForExit(3000); } catch { }
                }
                _process = null;
            }
        }

        private async Task WriteConfig()
        {
            Directory.CreateDirectory("/etc/tor");

            if (!Directory.Exists(DataDir))
            {
                Directory.CreateDirectory(DataDir);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(DataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            string config = $@"
User root
SocksPort 127.0.0.1:{SocksPort}
ControlPort 127.0.0.1:{ControlPort}
CookieAuthentication 0
DataDirectory {DataDir}
Log notice stdout
MaxCircuitDirtiness 60
ExcludeExitNodes {{gb}}
";
            await File.WriteAllTextAsync("/etc/tor/torrc", config);
        }

        private void Launch()
        {
            lock (_lock)
            {
                if (_process != null && !_process.HasExited) return;

                _logger.LogInformation("Starting Tor Process...");
                var psi = new ProcessStartInfo("tor", "-f /etc/tor/torrc")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                var process = new Process { StartInfo = psi };
                process.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    if (e.Data.Contains("[err]") || e.Data.Contains("[warn]")) _logger.LogWarning("[Tor Msg] {Line}", e.Data);
                    else _logger.LogDebug("[Tor] {Line}", e.Data);
                };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data != null && !e.Data.Contains("Bootstrapped") && !e.Data.Contains("notice"))
                        _logger.LogWarning("[Tor Msg] {Line}", e.Data);
                };

                try
                {
                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    _process = process;
                }
                catch (Exception ex)
                {
                    _logger.LogError("Tor could not be started: {Error}", ex.Message);
                }
            }
        }
    }
}
