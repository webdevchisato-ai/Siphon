using PuppeteerSharp;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace Siphon.Services.LegacyDownloaders.Video
{
    // PornHub fallback: opens the page, sniffs the network for HLS / DASH / MP4 streams
    // (the way Video DownloadHelper does), then downloads the best one with yt-dlp.
    public class PornHubDownloader
    {
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        private const string TorProxy = "socks5://127.0.0.1:9050";
        private static readonly string[] IgnoredHosts = { "adtng.com", "trafficjunky", "juicyads", "exoclick", "exosrv", "realsrv", "magsrv", "tsyndicate" };

        private static readonly Regex StreamInHtml = new(
            @"https?:(?:\\?/){2}[^""'\s<>\\]+?\.(?:m3u8|mpd)(?:\?[^""'\s<>\\]*)?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private enum StreamKind { File, HlsMedia, HlsMaster, Dash }

        private class Candidate
        {
            public string Url;
            public StreamKind Kind;
            public long Size;
            public int Order;
            public int Rank => Kind switch { StreamKind.HlsMaster => 3, StreamKind.Dash => 3, StreamKind.HlsMedia => 2, _ => 1 };
        }

        private readonly string _path, _url;
        private readonly DownloadJob _job;
        private readonly ILogger _logger;
        private readonly List<Candidate> _candidates = new();
        private readonly object _lock = new();
        private int _order;
        private string cookieString = null;

        public PornHubDownloader(string p, string u, string cookies, DownloadJob job, ILogger logger)
        {
            _path = p; _url = u; _job = job;
            _logger = logger;
            cookieString = cookies;
        }

        private static CookieParam[] ParseCookies(string header) =>
            (header ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(pair =>
                {
                    int i = pair.IndexOf('=');
                    return i > 0 ? new CookieParam { Name = pair[..i].Trim(), Value = pair[(i + 1)..].Trim(), Domain = ".pornhub.com" } : null;
                })
                .Where(c => c != null)
                .ToArray();

        public async Task Download(CancellationToken token)
        {
            string name = "Video_Download";
            IBrowser browser = null;
            var startedAt = DateTime.UtcNow;

            try
            {
                token.ThrowIfCancellationRequested();

                _job.Status = "Initializing PornHub Scraper...";
                _logger.LogInformation("HLS PornHubDownloader: Launching browser for {Url}", _url);
                await new BrowserFetcher().DownloadAsync();

                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[]
                    {
                        "--no-sandbox",
                        $"--proxy-server={TorProxy}",
                        "--autoplay-policy=no-user-gesture-required"
                    }
                });

                var page = await browser.NewPageAsync();
                await page.SetUserAgentAsync(UserAgent);
                await page.SetCookieAsync(ParseCookies(cookieString));
                await page.SetExtraHttpHeadersAsync(new Dictionary<string, string> { ["Accept-Language"] = "en-US,en;q=0.9" });


                // Passive sniffing only: nothing is blocked or changed
                page.Request += (s, e) => Consider(e.Request.Url, null, 0);
                page.Response += async (s, e) =>
                {
                    try
                    {
                        e.Response.Headers.TryGetValue("content-type", out var contentType);
                        long.TryParse(e.Response.Headers.TryGetValue("content-length", out var len) ? len : "0", out long size);
                        var kind = Consider(e.Response.Url, contentType, size);

                        // A master playlist lists the qualities; a media playlist is a single quality
                        if (kind == StreamKind.HlsMedia && size < 2_000_000)
                        {
                            var text = await e.Response.TextAsync();
                            if (text.Contains("#EXT-X-STREAM-INF")) Upgrade(e.Response.Url, StreamKind.HlsMaster);
                        }
                    }
                    catch { /* response body not available, ignore */ }
                };

                _job.Status = "Loading page...";
                _logger.LogInformation("HLS PornHubDownloader: Navigating to {Url}", _url);
                try
                {
                    await page.GoToAsync(_url, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 45000
                    }).WaitAsync(token);
                }
                catch (NavigationException) { /* keep going with whatever loaded */ }

                try
                {
                    var titleEl = await page.QuerySelectorAsync("h1") ?? await page.QuerySelectorAsync("title");
                    if (titleEl != null)
                    {
                        var raw = await page.EvaluateFunctionAsync<string>("e => e.innerText || e.textContent", titleEl);
                        if (!string.IsNullOrWhiteSpace(raw)) name = SharedScraperLogic.SanitizeFileName(raw, _path);
                    }
                }
                catch { }

                _job.Status = "Looking for video streams...";
                _logger.LogInformation("HLS PornHubDownloader: Waiting for streams on {Url}", _url);
                Candidate best = null;
                var pageStream = FindPageStream(await page.GetContentAsync());
                if (pageStream != null)
                {
                    _logger.LogInformation("HLS PornHubDownloader: Using the stream from the page's player data");
                    best = new Candidate { Url = pageStream, Kind = StreamKind.HlsMedia };
                }
                else
                {
                    _logger.LogWarning("HLS PornHubDownloader: No player data in the page (title: {Title}), sniffing instead", await page.GetTitleAsync());
                    best = await WaitForStream(page, token);
                }
                if (best == null) throw new Exception("No video stream found on this page.");

                // Cookies the stream may need, then free the browser before downloading
                string cookieHeader = null;
                try
                {
                    var cookies = await page.GetCookiesAsync(best.Url, _url);
                    if (cookies.Length > 0)
                        cookieHeader = string.Join("; ", cookies.GroupBy(c => c.Name).Select(g => $"{g.Key}={g.Last().Value}"));
                }
                catch { }

                await browser.CloseAsync();
                browser = null;

                token.ThrowIfCancellationRequested();

                _job.Filename = name;
                _job.FinalFilePath = Path.Combine(_path, $"{name}.mp4");
                _job.Status = best.Kind == StreamKind.File ? "Downloading video file..." : "Downloading stream...";
                _logger.LogInformation("HLS PornHubDownloader: Downloading {Kind} stream from {Url}", best.Kind, best.Url);

                await RunYtDlp(best.Url, name, cookieHeader, token);

                // yt-dlp may have chosen another container; point the job at the real file
                var finished = new[] { ".mp4", ".mkv", ".webm" }
                    .Select(ext => Path.Combine(_path, name + ext))
                    .FirstOrDefault(File.Exists);
                if (finished == null) throw new Exception("yt-dlp finished but no output file was found.");
                _job.FinalFilePath = finished;
            }
            catch (Exception ex)
            {
                _logger.LogError("HLS PornHubDownloader: Error downloading {Url}", _url);
                _logger.LogError("HLS PornHubDownloader: Exception: {Exception}", ex.ToString());
                if (browser != null && !browser.IsClosed) { try { await browser.CloseAsync(); } catch { } }
                CleanupPartial(name, startedAt);
                throw;
            }
        }

        // ---------- stream detection ----------

        private StreamKind? Consider(string url, string contentType, long size)
        {
            if (string.IsNullOrEmpty(url) || url.StartsWith("blob:") || url.StartsWith("data:")) return null;

            string path, host;
            try { var u = new Uri(url); path = u.AbsolutePath.ToLowerInvariant(); host = u.Host.ToLowerInvariant(); }
            catch { return null; }

            if (IgnoredHosts.Any(h => host.Contains(h))) return null;
            if (path.Contains("/creatives/") || path.Contains("preview") || path.Contains("thumb")) return null;

            // Segments are never the thing to download
            if (path.EndsWith(".ts") || path.EndsWith(".m4s") || path.EndsWith(".aac") || path.EndsWith(".vtt") || path.EndsWith(".key")) return null;

            string type = (contentType ?? "").ToLowerInvariant();
            StreamKind? kind = null;

            if (path.EndsWith(".m3u8") || type.Contains("mpegurl")) kind = StreamKind.HlsMedia;
            else if (path.EndsWith(".mpd") || type.Contains("dash+xml")) kind = StreamKind.Dash;
            else if (path.EndsWith(".mp4") || path.EndsWith(".webm") || path.EndsWith(".m4v") || path.EndsWith(".mov")
                     || type.StartsWith("video/"))
            {
                // Ignore tiny files such as ads and previews
                if (size > 0 && size < 1_000_000) return null;
                kind = StreamKind.File;
            }

            if (kind == null) return null;
            Add(url, kind.Value, size);
            return kind;
        }

        private void Add(string url, StreamKind kind, long size)
        {
            lock (_lock)
            {
                var existing = _candidates.FirstOrDefault(c => c.Url == url);
                if (existing != null)
                {
                    if (size > existing.Size) existing.Size = size;
                    return;
                }
                _candidates.Add(new Candidate { Url = url, Kind = kind, Size = size, Order = _order++ });
            }
        }

        private void Upgrade(string url, StreamKind kind)
        {
            lock (_lock)
            {
                var existing = _candidates.FirstOrDefault(c => c.Url == url);
                if (existing != null) existing.Kind = kind;
            }
        }

        private Candidate PickBest()
        {
            lock (_lock)
            {
                return _candidates
                    .OrderByDescending(c => c.Rank)
                    .ThenByDescending(c => c.Size)
                    .ThenBy(c => c.Order)
                    .FirstOrDefault();
            }
        }

        private bool HasAny() { lock (_lock) return _candidates.Count > 0; }

        private async Task<Candidate> WaitForStream(IPage page, CancellationToken token)
        {
            var deadline = DateTime.UtcNow.AddSeconds(35);
            DateTime? firstSeen = null;
            int round = 0;

            while (DateTime.UtcNow < deadline)
            {
                token.ThrowIfCancellationRequested();

                if (HasAny() && firstSeen == null) firstSeen = DateTime.UtcNow;

                // Give a master playlist a few seconds to show up after the first hit
                if (firstSeen != null && (DateTime.UtcNow - firstSeen.Value > TimeSpan.FromSeconds(4) || PickBest().Rank >= 3))
                    return PickBest();

                if (!HasAny())
                {
                    round++;
                    await TryPlayAsync(page, round >= 3);
                    await ScanHtmlForStreamsAsync(page);
                }

                await Task.Delay(1500, token);
            }

            return PickBest();
        }

        // Picks the highest-quality HLS entry from the player data PornHub puts in the page
        private static string FindPageStream(string html)
        {
            int start = html.IndexOf("\"mediaDefinitions\"", StringComparison.Ordinal);
            if (start < 0) return null;
            int open = html.IndexOf('[', start);
            if (open < 0) return null;

            int depth = 0, end = -1;
            for (int i = open; i < html.Length; i++)
            {
                if (html[i] == '[') depth++;
                else if (html[i] == ']' && --depth == 0) { end = i; break; }
            }
            if (end < 0) return null;

            try
            {
                using var doc = JsonDocument.Parse(html.Substring(open, end - open + 1));
                string bestUrl = null; int bestQuality = -1;
                foreach (var d in doc.RootElement.EnumerateArray())
                {
                    if (!d.TryGetProperty("format", out var f) || f.GetString() != "hls") continue;
                    if (!d.TryGetProperty("videoUrl", out var u) || u.ValueKind != JsonValueKind.String) continue;
                    var url = u.GetString();
                    if (string.IsNullOrWhiteSpace(url)) continue;

                    int q = 0;
                    if (d.TryGetProperty("quality", out var qe))
                    {
                        if (qe.ValueKind == JsonValueKind.String) int.TryParse(qe.GetString(), out q);
                        else if (qe.ValueKind == JsonValueKind.Number) q = qe.GetInt32();
                    }
                    if (q > bestQuality) { bestQuality = q; bestUrl = url; }
                }
                return bestUrl;
            }
            catch { return null; }
        }

        private static readonly string PlayScript = @"() => {
            try { document.querySelectorAll('video').forEach(v => { v.muted = true; const p = v.play(); if (p && p.catch) p.catch(() => {}); }); } catch (e) {}
            const sels = ['.vjs-big-play-button', '.jw-icon-display', '.plyr__control--overlaid', '.ytp-large-play-button',
                'button[aria-label*=""play"" i]', '[class*=""play-button"" i]', '[class*=""PlayButton"" i]', '.fp-play', '.mejs__overlay-button'];
            for (const s of sels) { const el = document.querySelector(s); if (el) { try { el.click(); } catch (e) {} } }
        }";

        private async Task TryPlayAsync(IPage page, bool useMouse)
        {
            foreach (var frame in page.Frames)
            {
                try { await frame.EvaluateFunctionAsync(PlayScript); } catch { }
            }

            if (!useMouse) return;

            // Real click in the middle of the biggest video or iframe (some players ignore script clicks)
            try
            {
                var rect = await page.EvaluateFunctionAsync<double[]>(@"() => {
                    let best = null, area = 0;
                    document.querySelectorAll('video, iframe').forEach(e => {
                        const r = e.getBoundingClientRect();
                        if (r.width * r.height > area) { area = r.width * r.height; best = r; }
                    });
                    return best ? [best.left + best.width / 2, best.top + best.height / 2] : null;
                }");
                if (rect != null && rect.Length == 2) await page.Mouse.ClickAsync((decimal)rect[0], (decimal)rect[1]);
            }
            catch { }
        }

        // Some players put the stream URL straight into the page or iframe source
        private async Task ScanHtmlForStreamsAsync(IPage page)
        {
            foreach (var frame in page.Frames)
            {
                try
                {
                    var html = await frame.GetContentAsync();
                    foreach (Match m in StreamInHtml.Matches(html))
                    {
                        var url = m.Value.Replace("\\/", "/");
                        Consider(url, null, 0);
                    }
                }
                catch { }
            }
        }

        // ---------- download ----------

        private async Task RunYtDlp(string streamUrl, string name, string cookieHeader, CancellationToken token)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "yt-dlp",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // ArgumentList handles quoting, so odd characters in URLs or names are safe
            foreach (var arg in new[]
            {
                "--proxy", TorProxy,
                "--no-playlist", "--newline",
                "-N", "4",
                "--retries", "10", "--fragment-retries", "10",
                "-f", "bv*+ba/b",
                "--merge-output-format", "mp4",
                "--remux-video", "mp4",
                "--user-agent", UserAgent,
                "--referer", _url
            }) startInfo.ArgumentList.Add(arg);

            if (!string.IsNullOrEmpty(cookieHeader))
            {
                startInfo.ArgumentList.Add("--add-header");
                startInfo.ArgumentList.Add($"Cookie: {cookieHeader}");
            }

            startInfo.ArgumentList.Add("-o");
            startInfo.ArgumentList.Add(Path.Combine(_path, name + ".%(ext)s"));
            startInfo.ArgumentList.Add(streamUrl);

            var errors = new StringBuilder();
            using var process = new Process { StartInfo = startInfo };

            process.OutputDataReceived += (s, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;

                var pct = Regex.Match(e.Data, @"\[download\]\s+(\d+\.?\d*)%");
                if (pct.Success && double.TryParse(pct.Groups[1].Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double p))
                {
                    _job.Progress = p;
                    _job.Status = "Downloading";
                }

                var speed = Regex.Match(e.Data, @"at\s+(\S+/s)");
                if (speed.Success) _job.DownloadSpeed = speed.Groups[1].Value;

                if (e.Data.Contains("[Merger]") || e.Data.Contains("[VideoRemuxer]") || e.Data.Contains("[FixupM3u8]"))
                    _job.Status = "Finalizing video...";
            };
            process.ErrorDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data)) lock (errors) errors.AppendLine(e.Data);
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            if (process.ExitCode != 0)
            {
                string last;
                lock (errors)
                {
                    last = errors.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .LastOrDefault(l => l.Contains("ERROR")) ?? errors.ToString().Trim();
                }
                throw new Exception($"yt-dlp failed for the detected stream: {last}");
            }

            _job.Progress = 100;
        }

        // Remove anything this attempt left behind (partial downloads, fragments)
        private void CleanupPartial(string name, DateTime startedAt)
        {
            try
            {
                foreach (var file in new DirectoryInfo(_path).GetFiles(name + ".*"))
                {
                    if (file.LastWriteTimeUtc >= startedAt.AddSeconds(-2))
                    {
                        try { file.Delete(); } catch { }
                    }
                }
            }
            catch { }
        }
    }
}