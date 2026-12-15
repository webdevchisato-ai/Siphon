using PuppeteerSharp;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Siphon.Services.LegacyDownloaders.Video
{
    // Leakedzone: the page keeps the video's HLS playlist address in a small scrambled string that is handed
    // to the player. We unscramble it ourselves, so the adverts the player loads (a VAST pre-roll)
    // can never be mistaken for the video the way the browser sniffer did.
    //
    // The playlist server turns away anything that isn't a real browser (yt-dlp, ffmpeg and curl all get 403),
    // so the playlist is fetched from inside the page. The video segments themselves are plain files on a CDN:
    // they are downloaded here, through the selected VPN, and joined into an mp4 with ffmpeg.
    public class LeakedzoneDownloader
    {
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        // Whatever VPN or Tor is selected in the UI (the same connection the other downloaders use)
        private const string Proxy = Siphon.Services.Vpn.VpnService.MainProxy;

        // file: f("....") in the page's player setup
        private static readonly Regex PlayerFile = new(@"file\s*:\s*f\(\s*[""']([^""']+)[""']\s*\)", RegexOptions.Compiled);
        private static readonly Regex TitleTag = new(@"<title[^>]*>(.*?)</title>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

        private const string FetchScript = @"async (u) => {
            const r = await fetch(u, { credentials: 'include' });
            if (!r.ok) throw new Error('HTTP ' + r.status);
            return await r.text();
        }";

        private readonly string _path, _url;
        private readonly DownloadJob _job;
        private readonly ILogger _logger;

        public LeakedzoneDownloader(string p, string u, DownloadJob job, ILogger logger)
        {
            _path = p; _url = u; _job = job;
            _logger = logger;
        }

        public async Task Download(CancellationToken token)
        {
            string name = "Video_Download";
            string partsDir = null;
            IBrowser browser = null;
            var startedAt = DateTime.UtcNow;

            try
            {
                token.ThrowIfCancellationRequested();

                _job.Status = "Initializing Leakedzone Scraper...";
                _logger.LogInformation("LeakedzoneDownloader: Launching browser for {Url}", _url);
                await new BrowserFetcher().DownloadAsync();

                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", $"--proxy-server={Proxy}" }
                });

                var page = await browser.NewPageAsync();
                await page.SetUserAgentAsync(UserAgent);

                _job.Status = "Loading page...";
                try
                {
                    await page.GoToAsync(_url, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 45000
                    }).WaitAsync(token);
                }
                catch (NavigationException) { /* keep going with whatever loaded */ }

                string html = await page.GetContentAsync();

                // Same steps as the page's own script: drop 16 characters from each end, reverse, base64-decode
                var match = PlayerFile.Match(html);
                if (!match.Success)
                    throw new Exception("No video found on this page (it may have been removed, or the site changed).");

                string playlistUrl = Decode(match.Groups[1].Value);
                if (!playlistUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("The page's video address could not be read.");

                var title = TitleTag.Match(html);
                if (title.Success)
                {
                    var raw = WebUtility.HtmlDecode(title.Groups[1].Value).Trim();
                    if (!string.IsNullOrWhiteSpace(raw)) name = SharedScraperLogic.SanitizeFileName(raw, _path);
                }

                _job.Status = "Reading video playlist...";
                _logger.LogInformation("LeakedzoneDownloader: Reading the playlist for {Name}", name);
                var (segments, totalSeconds) = await ReadPlaylist(page, playlistUrl);

                await browser.CloseAsync();
                browser = null;

                token.ThrowIfCancellationRequested();

                _job.Filename = name;
                _job.FinalFilePath = Path.Combine(_path, $"{name}.mp4");
                _logger.LogInformation("LeakedzoneDownloader: Downloading {Count} segments (~{Seconds:0}s of video)", segments.Count, totalSeconds);

                partsDir = Path.Combine(_path, name + ".parts");
                Directory.CreateDirectory(partsDir);
                string joined = Path.Combine(partsDir, "all.ts");

                await DownloadSegments(segments, partsDir, joined, token);
                await Remux(joined, Path.Combine(_path, name + ".mp4"), token);

                _job.FinalFilePath = Path.Combine(_path, name + ".mp4");
                _job.Progress = 100;
            }
            catch (Exception ex)
            {
                _logger.LogError("LeakedzoneDownloader: Error downloading {Url}", _url);
                _logger.LogError("LeakedzoneDownloader: Exception: {Exception}", ex.ToString());
                if (browser != null && !browser.IsClosed) { try { await browser.CloseAsync(); } catch { } }
                CleanupPartial(name, startedAt);
                throw;
            }
            finally
            {
                if (partsDir != null) { try { Directory.Delete(partsDir, true); } catch { } }
            }
        }

        private static string Decode(string scrambled)
        {
            if (scrambled.Length <= 32) throw new Exception("The page's video address is too short to be valid.");

            var chars = scrambled.Substring(16, scrambled.Length - 32).ToCharArray();
            Array.Reverse(chars);
            var b64 = new string(chars);
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');

            return Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        }

        // ---------- playlist ----------

        private async Task<(List<string> Segments, double Seconds)> ReadPlaylist(IPage page, string playlistUrl)
        {
            string text = await page.EvaluateFunctionAsync<string>(FetchScript, playlistUrl);

            // A master playlist lists the qualities: take the best one
            if (text.Contains("#EXT-X-STREAM-INF"))
            {
                string best = null; long bestBandwidth = -1;
                var lines = text.Split('\n', StringSplitOptions.TrimEntries);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].StartsWith("#EXT-X-STREAM-INF")) continue;
                    var bw = Regex.Match(lines[i], @"BANDWIDTH=(\d+)");
                    long bandwidth = bw.Success ? long.Parse(bw.Groups[1].Value) : 0;
                    var next = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("#"));
                    if (next != null && bandwidth > bestBandwidth) { best = next; bestBandwidth = bandwidth; }
                }
                if (best == null) throw new Exception("The playlist lists no video quality.");

                playlistUrl = new Uri(new Uri(playlistUrl), best).ToString();
                text = await page.EvaluateFunctionAsync<string>(FetchScript, playlistUrl);
            }

            if (Regex.IsMatch(text, @"#EXT-X-KEY:METHOD=(?!NONE)"))
                throw new Exception("This video is encrypted, which this downloader does not support.");

            var segments = new List<string>();
            double seconds = 0;
            foreach (var raw in text.Split('\n', StringSplitOptions.TrimEntries))
            {
                if (raw.StartsWith("#EXTINF:"))
                {
                    var m = Regex.Match(raw, @"#EXTINF:([\d.]+)");
                    if (m.Success) seconds += double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (raw.Length > 0 && !raw.StartsWith("#"))
                {
                    segments.Add(new Uri(new Uri(playlistUrl), raw).ToString());
                }
            }

            if (segments.Count == 0) throw new Exception("The playlist has no video in it.");
            return (segments, seconds);
        }

        // ---------- download ----------

        private async Task DownloadSegments(List<string> segments, string partsDir, string joinedFile, CancellationToken token)
        {
            using var handler = new HttpClientHandler { Proxy = new WebProxy(Proxy), UseProxy = true };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            client.DefaultRequestHeaders.Add("User-Agent", UserAgent);
            client.DefaultRequestHeaders.Add("Referer", _url);

            int done = 0;
            long bytes = 0;
            var clock = Stopwatch.StartNew();
            var gate = new SemaphoreSlim(4);

            _job.Status = "Downloading";

            var tasks = segments.Select(async (url, index) =>
            {
                await gate.WaitAsync(token);
                try
                {
                    string file = Path.Combine(partsDir, $"{index:D6}.part");
                    for (int attempt = 1; ; attempt++)
                    {
                        try
                        {
                            var data = await client.GetByteArrayAsync(url, token);
                            await File.WriteAllBytesAsync(file, data, token);

                            long total = Interlocked.Add(ref bytes, data.Length);
                            int count = Interlocked.Increment(ref done);
                            _job.Progress = count * 100.0 / segments.Count;
                            _job.DownloadSpeed = $"{total / 1024.0 / Math.Max(1, clock.Elapsed.TotalSeconds):0} KB/s";
                            return;
                        }
                        catch (Exception) when (attempt < 4 && !token.IsCancellationRequested)
                        {
                            await Task.Delay(1000 * attempt, token);
                        }
                    }
                }
                finally { gate.Release(); }
            }).ToList();

            await Task.WhenAll(tasks);

            // Segments are MPEG-TS, which can simply be laid end to end
            _job.Status = "Joining video...";
            await using var output = File.Create(joinedFile);
            for (int i = 0; i < segments.Count; i++)
            {
                await using var part = File.OpenRead(Path.Combine(partsDir, $"{i:D6}.part"));
                await part.CopyToAsync(output, token);
            }
        }

        private async Task Remux(string joinedFile, string outputFile, CancellationToken token)
        {
            _job.Status = "Finalizing video...";

            var startInfo = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in new[]
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", joinedFile,
                "-c", "copy", "-bsf:a", "aac_adtstoasc",
                "-movflags", "+faststart",
                outputFile
            }) startInfo.ArgumentList.Add(arg);

            var errors = new StringBuilder();
            using var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (s, e) => { };
            process.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) lock (errors) errors.AppendLine(e.Data); };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            if (process.ExitCode != 0 || !File.Exists(outputFile))
            {
                string detail;
                lock (errors) detail = errors.ToString().Trim();
                throw new Exception($"ffmpeg could not build the video file: {detail}");
            }
        }

        // Remove anything this attempt left behind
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