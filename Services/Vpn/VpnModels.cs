namespace Siphon.Services.Vpn
{
    public enum VpnKind { Tor, WireGuard, Socks5 }

    // One selectable connection: Tor, one WireGuard .conf, or one SOCKS5 server from vpn.json
    public record VpnProfile(string Id, string Provider, string Location, VpnKind Kind)
    {
        public string? ConfPath { get; init; }
        public Socks5Entry? Socks { get; init; }
    }

    // Where the relay sends traffic for a profile
    public record VpnUpstream(string Host, int Port, string? Username = null, string? Password = null);

    public class Socks5Entry
    {
        public string Provider { get; set; } = "";
        public string Location { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; } = 1080;
        public string? Username { get; set; }
        public string? Password { get; set; }
    }

    // Config/vpn.json
    public class VpnSettings
    {
        public string Active { get; set; } = "tor";
        public string? Pawchive { get; set; }
        public List<Socks5Entry> Socks5 { get; set; } = new();
    }

    public record VpnChannelStatus(string? ProfileId, string Provider, string Location, string Ip, string Country, bool IsBusy, string? Error);

    public record VpnProfileInfo(string Id, string Provider, string Location, string Kind);

    public record VpnStatus(VpnChannelStatus Main, VpnChannelStatus Pawchive, IReadOnlyList<VpnProfileInfo> Profiles);
}
