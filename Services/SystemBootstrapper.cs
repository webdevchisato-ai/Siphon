using System.Diagnostics;

namespace Siphon.Services
{
    // Startup housekeeping. Tor now lives in Services/Vpn.
    public class SystemBootstrapper : IHostedService
    {
        private readonly ILogger<SystemBootstrapper> _logger;

        public SystemBootstrapper(ILogger<SystemBootstrapper> logger) => _logger = logger;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Bootstrapping System Dependencies (v2)...");

            _ = Task.Run(() =>
            {
                try
                {
                    var psi = new ProcessStartInfo("pip", "install --upgrade yt-dlp --break-system-packages") { CreateNoWindow = true, UseShellExecute = false };
                    Process.Start(psi)?.WaitForExit();
                }
                catch (Exception ex) { _logger.LogWarning("yt-dlp update failed: {Error}", ex.Message); }
            });

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
