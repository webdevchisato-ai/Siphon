using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Services.Vpn
{
    // Owns every outbound VPN/Tor connection.
    //   127.0.0.1:9050 -> whatever is selected in the UI (Tor, WireGuard or SOCKS5)
    //   127.0.0.1:9060 -> the Pawchive connection (a VPN only, never Tor)
    public class VpnService : IHostedService
    {
        public const string MainProxy = "socks5://127.0.0.1:9050";
        public const string PawchiveProxy = "socks5://127.0.0.1:9060";

        public const string MainChannel = "main";
        public const string PawchiveChannel = "pawchive";
        private const string TorId = "tor";

        private class ChannelState
        {
            public string Ip = "Initializing...";
            public string Country = "Unknown";
            public bool Busy;
            public string? Error;
            public string? BlockedId; // a profile that came out in the UK: refuse to route through it
            public readonly SemaphoreSlim Gate = new(1, 1); // one switch at a time, per channel
        }

        private readonly ILogger<VpnService> _logger;
        private readonly TorProcess _tor;
        private readonly WireGuardProcesses _wireGuard;
        private readonly SocksRelay _mainRelay;
        private readonly SocksRelay _pawchiveRelay;
        private readonly object _saveLock = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly ChannelState _main = new();
        private readonly ChannelState _pawchive = new() { Ip = "Not checked" };

        private readonly string _configFile = Path.Combine(Directory.GetCurrentDirectory(), "Config", "vpn.json");
        private readonly string _profileDir = Path.Combine(Directory.GetCurrentDirectory(), "Config", "vpn");
        private VpnSettings _settings = new();
        private bool _settingsReadable = true;

        public VpnService(ILogger<VpnService> logger)
        {
            _logger = logger;
            _tor = new TorProcess(logger);
            _wireGuard = new WireGuardProcesses(logger);
            _mainRelay = new SocksRelay(9050, ct => Resolve(MainChannel, ct), logger);
            _pawchiveRelay = new SocksRelay(9060, ct => Resolve(PawchiveChannel, ct), logger);
        }

        // Shorthand for the currently selected (main) connection
        public string CurrentIp => _main.Ip;
        public string CurrentCountry => _main.Country;
        public bool IsRotating => _main.Busy;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            LoadSettings();
            Directory.CreateDirectory(_profileDir);

            if (FindProfile(_settings.Active) == null)
            {
                _logger.LogWarning("Saved VPN profile {Profile} no longer exists, using Tor.", _settings.Active);
                _settings.Active = TorId;
            }

            await _tor.StartAsync();
            _mainRelay.Start();
            _pawchiveRelay.Start();

            // Don't hold up app startup while the connections come up
            _ = Task.Run(VerifyOnStartup);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _stop.Cancel();
            _mainRelay.Stop();
            _pawchiveRelay.Stop();
            _wireGuard.StopAll();
            _tor.Stop();
            return Task.CompletedTask;
        }

        // ---------- profiles ----------

        public List<VpnProfile> GetProfiles()
        {
            var profiles = new List<VpnProfile> { new(TorId, "Tor", "Automatic", VpnKind.Tor) };

            // Config/vpn/<Provider>/<Location>.conf
            if (Directory.Exists(_profileDir))
            {
                foreach (var providerDir in Directory.GetDirectories(_profileDir).OrderBy(d => d))
                {
                    var provider = Path.GetFileName(providerDir);
                    foreach (var conf in Directory.GetFiles(providerDir, "*.conf").OrderBy(f => f))
                    {
                        var location = Path.GetFileNameWithoutExtension(conf);
                        profiles.Add(new VpnProfile($"wg:{provider}/{location}", provider, location, VpnKind.WireGuard) { ConfPath = conf });
                    }
                }
            }

            foreach (var entry in _settings.Socks5.Where(e => !string.IsNullOrWhiteSpace(e.Host)))
            {
                profiles.Add(new VpnProfile($"socks:{entry.Provider}/{entry.Location}", entry.Provider, entry.Location, VpnKind.Socks5) { Socks = entry });
            }

            return profiles;
        }

        private VpnProfile? FindProfile(string? id) => GetProfiles().FirstOrDefault(p => p.Id == id);

        private VpnProfile? ProfileFor(string channel)
        {
            if (channel == MainChannel) return FindProfile(_settings.Active);

            var vpns = GetProfiles().Where(p => p.Kind != VpnKind.Tor).ToList();
            if (string.IsNullOrEmpty(_settings.Pawchive)) return vpns.FirstOrDefault();
            return vpns.FirstOrDefault(p => p.Id == _settings.Pawchive);
        }

        private ChannelState StateFor(string channel) => channel == PawchiveChannel ? _pawchive : _main;

        private async Task<VpnUpstream> Connect(VpnProfile profile, CancellationToken ct) => profile.Kind switch
        {
            VpnKind.Tor => new VpnUpstream("127.0.0.1", TorProcess.SocksPort),
            VpnKind.WireGuard => new VpnUpstream("127.0.0.1", await _wireGuard.EnsureStartedAsync(profile, ct)),
            _ => new VpnUpstream(profile.Socks!.Host, profile.Socks.Port, profile.Socks.Username, profile.Socks.Password)
        };

        // Called by the relays for every new connection. Null = refuse (never go out directly).
        private async Task<VpnUpstream?> Resolve(string channel, CancellationToken ct)
        {
            var profile = ProfileFor(channel);
            if (profile == null || profile.Id == StateFor(channel).BlockedId) return null;
            return await Connect(profile, ct);
        }

        // ---------- switching and rotating ----------

        // Switches a channel to a profile. The new connection is checked first; if it fails, nothing changes.
        public async Task SelectAsync(string channel, string profileId)
        {
            var state = StateFor(channel);
            await state.Gate.WaitAsync();
            state.Busy = true;
            state.Error = null;
            try
            {
                var profile = FindProfile(profileId);
                if (profile == null) { state.Error = "That profile no longer exists."; return; }
                if (channel == PawchiveChannel && profile.Kind == VpnKind.Tor) { state.Error = "Pawchive blocks Tor, pick a VPN."; return; }

                var check = await Check(profile);
                if (!check.Ok) { state.Error = $"{profile.Provider} {profile.Location}: {check.Problem}"; return; }

                Apply(channel, profile, check);
            }
            finally
            {
                await Prune(channel);
                state.Busy = false;
                state.Gate.Release();
            }
        }

        // Tor: new identity. VPN: the next location from the same provider.
        public async Task RotateAsync(string channel)
        {
            var state = StateFor(channel);
            await state.Gate.WaitAsync();
            state.Busy = true;
            state.Error = null;
            try
            {
                var current = ProfileFor(channel);
                if (current == null) { state.Error = "No VPN profile is set up."; return; }

                if (current.Kind == VpnKind.Tor)
                {
                    await RotateTor(channel, current);
                    return;
                }

                var siblings = GetProfiles().Where(p => p.Kind != VpnKind.Tor && p.Provider == current.Provider).ToList();
                int start = siblings.FindIndex(p => p.Id == current.Id);
                var candidates = Enumerable.Range(1, siblings.Count).Select(i => siblings[(start + i) % siblings.Count]).ToList();

                int silent = 0; // servers in a row that never answered
                foreach (var candidate in candidates)
                {
                    if (candidate.Id == current.Id)
                    {
                        if (siblings.Count > 1) continue;
                        await _wireGuard.StopAsync(candidate.Id); // only one location: reconnect it
                    }

                    var check = await Check(candidate);
                    if (check.Ok)
                    {
                        Apply(channel, candidate, check);
                        if (siblings.Count == 1) state.Error = "Only one location for this provider, so the IP may not change.";
                        return;
                    }
                    state.Error = $"{candidate.Location}: {check.Problem}";

                    // Silence from two different servers points at the account or key, so stop trying
                    silent = _wireGuard.NeverAnswered(candidate.Id) ? silent + 1 : 0;
                    if (silent >= 2) return;
                }
            }
            finally
            {
                await Prune(channel);
                state.Busy = false;
                state.Gate.Release();
            }
        }

        // New circuits on the running Tor, checking that the exit IP really changed
        private async Task RotateTor(string channel, VpnProfile tor)
        {
            var state = StateFor(channel);
            // Don't interrupt a Tor that is still connecting
            await _tor.WaitForBootstrapAsync(TimeSpan.FromSeconds(60), _stop.Token);
            string previous = state.Ip;
            state.Ip = "Getting a new IP...";
            state.Country = "Pending...";

            CheckResult? last = null;
            for (int attempt = 1; attempt <= 4 && !_stop.IsCancellationRequested; attempt++)
            {
                // Tor accepts a new identity only once every 10 seconds
                if (attempt > 1) await Task.Delay(TimeSpan.FromSeconds(10), _stop.Token);

                bool stuck = attempt == 4 && last is not { Ok: true };
                if (stuck || !await _tor.NewIdentityAsync()) await _tor.RestartAsync(wipeData: stuck);
                else await Task.Delay(500, _stop.Token);

                last = await Check(tor);
                if (last.Ok && last.Ip != previous) { Apply(channel, tor, last); return; }
            }

            if (last is { Ok: true })
            {
                Apply(channel, tor, last);
                state.Error = "Tor gave the same exit again, try once more.";
                return;
            }

            state.Ip = "Error";
            state.Country = "Unknown";
            state.Error = last?.Problem;
        }

        public VpnStatus GetStatus()
        {
            var profiles = GetProfiles().Select(p => new VpnProfileInfo(p.Id, p.Provider, p.Location, p.Kind.ToString())).ToList();
            return new VpnStatus(ChannelStatus(MainChannel), ChannelStatus(PawchiveChannel), profiles);
        }

        private VpnChannelStatus ChannelStatus(string channel)
        {
            var profile = ProfileFor(channel);
            var state = StateFor(channel);
            if (profile == null)
                return new VpnChannelStatus(null, "None", "", "-", "Not set up", state.Busy, state.Error);

            return new VpnChannelStatus(profile.Id, profile.Provider, profile.Location, state.Ip, state.Country, state.Busy, state.Error);
        }

        private void Apply(string channel, VpnProfile profile, CheckResult check)
        {
            var state = StateFor(channel);
            if (channel == PawchiveChannel) _settings.Pawchive = profile.Id;
            else _settings.Active = profile.Id;

            state.Ip = check.Ip;
            state.Country = check.Country;
            state.BlockedId = null;
            state.Error = null;
            SaveSettings();
            _logger.LogInformation("VPN {Channel} now using {Profile}: {Ip} ({Country})", channel, profile.Id, check.Ip, check.Country);
        }

        private Task Prune(string channel)
        {
            // Leave tunnels alone while the other channel is testing one
            if (StateFor(channel == MainChannel ? PawchiveChannel : MainChannel).Busy) return Task.CompletedTask;

            var selected = new[] { ProfileFor(MainChannel)?.Id, ProfileFor(PawchiveChannel)?.Id };
            return _wireGuard.PruneAsync(
                id => selected.Contains(id),
                port => _mainRelay.ActiveConnections(port) + _pawchiveRelay.ActiveConnections(port) > 0);
        }

        // ---------- checking ----------

        private record CheckResult(bool Ok, string Ip, string Country, string? Problem, bool IsUk = false);

        // Looks up the public IP through the given profile (without switching to it)
        private async Task<CheckResult> Check(VpnProfile profile)
        {
            try
            {
                if (profile.Kind == VpnKind.Tor && !await _tor.WaitForBootstrapAsync(TimeSpan.FromSeconds(60), _stop.Token))
                    return new CheckResult(false, "Error", "Unknown", "Tor has not finished connecting");

                var upstream = await Connect(profile, _stop.Token);
                var proxy = new WebProxy($"socks5://{upstream.Host}:{upstream.Port}");
                if (!string.IsNullOrEmpty(upstream.Username))
                    proxy.Credentials = new NetworkCredential(upstream.Username, upstream.Password);

                using var client = new HttpClient(new HttpClientHandler { Proxy = proxy, UseProxy = true });
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

                var (ip, country) = await LookupExit(client, profile);

                if (country is "GB" or "UK")
                    return new CheckResult(false, ip, $"{country} (Blocked)", "that exit is in the UK", true);

                return new CheckResult(true, ip, country, null);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("VPN check failed for {Profile}: {Error}", profile.Id, ex.Message);
                string problem = profile.Kind == VpnKind.WireGuard && _wireGuard.NeverAnswered(profile.Id)
                    ? "the server never answered. Check your account has time left and this config's key is still listed on it"
                    : $"could not connect ({ex.Message})";
                return new CheckResult(false, "Error", "Unknown", problem);
            }
        }

        // Several lookup sites, because any one of them can be slow or rate-limited for a given exit.
        // country.is is last: it reports Tor exits as "T1" instead of a country.
        private static readonly (string Url, string Ip, string Country)[] IpServices =
        {
            ("https://ipwho.is/", "ip", "country_code"),
            ("http://ip-api.com/json/", "query", "countryCode"),
            ("https://api.country.is/", "ip", "country")
        };

        private async Task<(string Ip, string Country)> LookupExit(HttpClient client, VpnProfile profile)
        {
            Exception? last = null;
            foreach (var service in IpServices)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));

                    var json = JsonNode.Parse(await client.GetStringAsync(service.Url, timeout.Token));
                    var ip = json?[service.Ip]?.ToString();
                    var country = json?[service.Country]?.ToString();
                    if (!string.IsNullOrEmpty(ip) && !string.IsNullOrEmpty(country))
                        return (ip, country == "T1" ? "Tor" : country);
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    last = ex;
                    if (profile.Kind == VpnKind.WireGuard && _wireGuard.NeverAnswered(profile.Id)) break;
                }
            }
            throw last ?? new IOException("no lookup service gave an answer");
        }

        private async Task VerifyOnStartup()
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token);
                await VerifyChannel(MainChannel);
                if (ProfileFor(PawchiveChannel) != null) await VerifyChannel(PawchiveChannel);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "VPN startup check failed."); }
        }

        private async Task VerifyChannel(string channel)
        {
            var profile = ProfileFor(channel);
            if (profile == null) return;

            var state = StateFor(channel);
            CheckResult check;
            await state.Gate.WaitAsync(_stop.Token);
            state.Busy = true;
            try
            {
                // The user may have switched while we were waiting
                profile = ProfileFor(channel);
                if (profile == null) return;

                check = await Check(profile);
                state.Ip = check.Ip;
                state.Country = check.Country;
                if (check.Ok) return;

                state.Error = check.Problem;
                if (check.IsUk) state.BlockedId = profile.Id;
            }
            finally
            {
                state.Busy = false;
                state.Gate.Release();
            }

            await RotateAsync(channel);
        }

        // ---------- settings ----------

        private void LoadSettings()
        {
            try
            {
                if (File.Exists(_configFile))
                    _settings = JsonSerializer.Deserialize<VpnSettings>(File.ReadAllText(_configFile),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new VpnSettings();
            }
            catch (Exception ex)
            {
                _settingsReadable = false; // don't overwrite a file the user needs to fix
                _logger.LogError("Config/vpn.json could not be read, so changes won't be saved: {Error}", ex.Message);
            }
            _settings.Socks5 ??= new();
        }

        private void SaveSettings()
        {
            if (!_settingsReadable) return;
            try
            {
                lock (_saveLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_configFile)!);
                    File.WriteAllText(_configFile, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
                }
            }
            catch (Exception ex) { _logger.LogWarning("Could not save vpn.json: {Error}", ex.Message); }
        }
    }
}
