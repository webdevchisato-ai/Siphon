using System.Text.Json;

namespace Siphon.Services
{
    public class ProviderService
    {
        private static readonly string[] Defaults =
        {
            "eporner.com", "pornhub.com", "hanime.tv", "coomer.st", "coomer.su", "coomer.cr",
            "kemono.cr", "kemono.su", "kemono.cu", "kemono.st", "hentaidude.xxx",
            "rule34video.com", "rule34.xxx", "reddit.com", "coomerfans.com", "missav.ws", "bunkr.cr", "balbums.st", "pawchive.pw"
        };

        private readonly string _path = Path.Combine(Directory.GetCurrentDirectory(), "Config", "providers.json");
        private readonly object _lock = new();

        public List<string> GetProviders()
        {
            lock (_lock)
            {
                if (!File.Exists(_path))
                {
                    var seed = Defaults.ToList();
                    Write(seed);
                    return seed;
                }
                try { return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_path)) ?? new List<string>(); }
                catch { return Defaults.ToList(); }
            }
        }

        public void SetProviders(IEnumerable<string> domains)
        {
            var clean = domains.Select(Normalize).Where(d => !string.IsNullOrEmpty(d)).Distinct().OrderBy(d => d).ToList();
            lock (_lock) { Write(clean); }
        }

        // Accepts "https://www.Example.com/path" or "example.com" and returns "example.com"
        public static string Normalize(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return "";
            var s = input.Trim().ToLowerInvariant();
            if (s.Contains("://") && Uri.TryCreate(s, UriKind.Absolute, out var uri)) s = uri.Host;
            else s = s.Split('/', '?', '#')[0];
            s = s.Split(':')[0];
            if (s.StartsWith("www.")) s = s[4..];
            return s.Contains(' ') || !s.Contains('.') ? "" : s;
        }

        private void Write(List<string> list)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(list));
        }
    }
}