using HtmlAgilityPack;
using Microsoft.AspNetCore.SignalR;
using PuppeteerExtraSharp;
using PuppeteerExtraSharp.Plugins.ExtraStealth;
using PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions;
using PuppeteerSharp;
using Siphon.Services.LegacyDownloaders;
using Siphon.Services.LegacyDownloaders.Video;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Services
{
    public class VideoDownloader
    {
        private readonly IWebHostEnvironment _env;
        private readonly ILogger<VideoDownloader> _logger;
        private readonly string _downloadPath;
        private readonly string _configPath;
        private string _phpSessId = "";
        private string _eprns = "";
        private string _coomerSession = "";
        private string _kemonoSession = "";
        private string _cfClearance = "";
        private string _mangaViewCookie = "";
        private string _HentaiDudeAgent = "";
        private string _rule34UserID = "";
        private string _rule34APIKey = "";
        private string _redditCookie = "";
        private string _javinfoApiKey = "";
        private string _rule34VideoSession = "";
        private string _pawchiveSession = "";
        private string _pornhubCookies;
        private static readonly string[] LegacyHosts =
        {
            "eporner.com", "pornhub.com", "hanime.tv", "coomer.st", "kemono.cr", "hentaidude.xxx",
            "rule34video.com", "rule34.xxx", "reddit.com", "coomerfans.com", "missav.ws", "bunkr.cr", "balbums.st", "pawchive.pw", "onlyfaphouse.com", "coomer1.com", "leakedzone.com"
        };

        public VideoDownloader(IWebHostEnvironment env, ILogger<VideoDownloader> logger)
        {
            _env = env;
            _logger = logger;
            _downloadPath = Path.Combine(_env.WebRootPath, "Pending");
            _configPath = Path.Combine(Directory.GetCurrentDirectory(), "Config", "scraper_config.txt");
            if (!Directory.Exists(_downloadPath)) Directory.CreateDirectory(_downloadPath);
            LoadLegacyConfig();
        }

        public async Task ProcessDownload(DownloadJob job)
        {
            CancellationToken token = job.Cts.Token;

            try
            {
                await FetchMetadata(job, token);
                if (token.IsCancellationRequested) throw new OperationCanceledException();

                bool ytDlpSuccess = await TryYtDlp(job, token);
                if (ytDlpSuccess)
                {
                    job.Status = "Completed";
                    job.Progress = 100;
                    job.DownloadSpeed = "";
                    return;
                }

                if (token.IsCancellationRequested) throw new OperationCanceledException();

                job.Status = "yt-dlp failed. Reverting...";
                await Task.Delay(1000, token);

                string url = job.Url;
                string host = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Host.ToLowerInvariant() : "";

                bool completedViaLegacy = false;

                switch (host)
                {
                    case var _ when HostIs(host, "eporner.com"):
                        completedViaLegacy = await TryLegacyAsync("Eporner", () =>
                            new EpornerDownloader(_downloadPath, url, job, _phpSessId, _eprns).Download(token));
                        break;

                    case var _ when HostIs(host, "pornhub.com"):
                        completedViaLegacy = await TryLegacyAsync("PornHub", () =>
                            new PornHubDownloader(_downloadPath, url, _pornhubCookies, job, _logger).Download(token));
                        break;

                    case var _ when HostIs(host, "hanime.tv"):
                        completedViaLegacy = await TryLegacyAsync("Hanime", () =>
                            new HanimeDownloader(_downloadPath, url, job, _logger).Download(token));
                        break;

                    case var _ when HostIs(host, "coomer.st"):
                        completedViaLegacy = await TryLegacyAsync("Coomer", () =>
                            new CoomerDownloader(_downloadPath, url, job, _coomerSession, _logger, _env).Download(token));
                        break;

                    case var _ when HostIs(host, "kemono.cr"):
                        completedViaLegacy = await TryLegacyAsync("Kemono", () =>
                            new KemonoDownloader(_downloadPath, url, job, _kemonoSession, _logger, _env).Download(token));
                        break;

                    case var _ when HostIs(host, "hentaidude.xxx"):
                        completedViaLegacy = await TryLegacyAsync("HentaiDude", () =>
                            new HentaiDudeDownloader(_downloadPath, url, job, _logger, _cfClearance, _mangaViewCookie, _HentaiDudeAgent).Download(token));
                        break;

                    case var _ when HostIs(host, "rule34video.com"):
                        completedViaLegacy = await TryLegacyAsync("Rule34Video", () =>
                            new Rule34VideoDownloader(_downloadPath, url, job, _logger, new Dictionary<string, string>()).Download(token));
                        break;

                    case var _ when HostIs(host, "rule34.xxx"):
                        completedViaLegacy = await TryLegacyAsync("Rule34", () =>
                            new Rule34Downloader(_downloadPath, url, job, _logger, _rule34UserID, _rule34APIKey).Download(token));
                        break;

                    case var _ when HostIs(host, "reddit.com"):
                        completedViaLegacy = await TryLegacyAsync("Reddit", () =>
                            new RedditDownloader(_downloadPath, url, job, _redditCookie, _logger, _env).Download(token));
                        break;

                    case var _ when HostIs(host, "coomerfans.com"):
                        completedViaLegacy = await TryLegacyAsync("CoomerFans", () =>
                            new CoomerFansDownloader(_downloadPath, url, job, _coomerSession, _logger, _env).Download(token));
                        break;

                    case var _ when HostIs(host, "missav.ws"):
                        completedViaLegacy = await TryLegacyAsync("Missav", () =>
                            new MissavDownloader(_downloadPath, url, job, _javinfoApiKey, _logger, _env).Download(token));
                        break;

                    case var _ when HostIs(host, "bunkr.cr"):
                        completedViaLegacy = await TryLegacyAsync("Bunkr", () =>
                            new BunkrDownloader(_downloadPath, url, job).Download(token));
                        break;

                    case var _ when HostIs(host, "balbums.st"):
                        completedViaLegacy = await TryLegacyAsync("Balbums", () =>
                            new BalbumsDownloader(_downloadPath, url, job).Download(token));
                        break;

                    case var _ when HostIs(host, "pawchive.pw"):
                        completedViaLegacy = await TryLegacyAsync("Pawchive", () =>
                            new PawchiveDownloader(_downloadPath, url, job, _pawchiveSession, _logger, _env).Download(token));
                        break;

                    case var _ when HostIs(host, "onlyfaphouse.com"):
                        completedViaLegacy = await TryLegacyAsync("OnlyFapHouse", () =>
                            new OnlyfapHouseDownloader(_downloadPath, url, job, _logger, _env).Download(token));
                        break;

                    case var _ when HostIs(host, "coomer1.com"):
                        completedViaLegacy = await TryLegacyAsync("Coomer1", () =>
                            new Coomer1Downloader(_downloadPath, url, job, _logger, _env).Download(token));
                        break;

                    case var _ when HostIs(host, "leakedzone.com"):
                        completedViaLegacy = await TryLegacyAsync("Leakedzone", () =>
                            new LeakedzoneDownloader(_downloadPath, url, job, _logger).Download(token));
                        break;

                    default:
                        // No site-specific downloader for this host
                        break;
                }

                if (completedViaLegacy)
                {
                    job.Status = "Completed via Legacy";
                }
                else
                {
                    job.Status = host != "" && IsKnownLegacyHost(host)
                        ? "Legacy downloader failed. Trying HLS Universal Downloader..."
                        : "Using HLS Universal Downloader...";

                    await new UniversalDownloader(_downloadPath, url, job, _logger).Download(token);
                    job.Status = "Completed via HLS Universal Downloader";
                }

                job.Progress = 100;
            }
            catch (OperationCanceledException)
            {
                // CLEANUP FILES
                if (!string.IsNullOrEmpty(job.FinalFilePath) && File.Exists(job.FinalFilePath))
                    try { File.Delete(job.FinalFilePath); } catch { }

                // Cleanup partials
                if (!string.IsNullOrEmpty(job.Filename))
                {
                    var partials = Directory.GetFiles(_downloadPath, $"*{job.Filename}*.part");
                    foreach (var p in partials) try { File.Delete(p); } catch { }
                }

                throw;
            }
        }

        // Runs a site-specific downloader. Returns true on success, false on failure (so the caller can fall back).
        // A user cancel is rethrown so the job stops instead of falling back.
        private async Task<bool> TryLegacyAsync(string site, Func<Task> run)
        {
            try
            {
                await run();
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Site} legacy downloader failed, falling back to Universal: {Message}", site, ex.Message);
                return false;
            }
        }

        private static bool IsKnownLegacyHost(string host) => LegacyHosts.Any(d => HostIs(host, d));

        // True for the domain itself and any subdomain (www.reddit.com, old.reddit.com, ...)
        private static bool HostIs(string host, string domain) =>
            host == domain || host.EndsWith("." + domain);

        private async Task FetchMetadata(DownloadJob job, CancellationToken token)
        {
            job.Status = "Fetching info...";
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "yt-dlp",
                    Arguments = $"--dump-json --skip-download --proxy socks5://127.0.0.1:9050 \"{job.Url}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var process = new Process { StartInfo = startInfo };
                string jsonOutput = "";
                process.OutputDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) jsonOutput += e.Data; };

                process.Start();
                process.BeginOutputReadLine();
                await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(60), token);

                if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(jsonOutput))
                {
                    var node = JsonNode.Parse(jsonOutput);
                    string title = node?["title"]?.ToString();
                    string thumb = node?["thumbnail"]?.ToString();

                    if (job.Url.Contains("rule34video.com"))
                    {
                        title = ExtractRule34VideoTitle(job.Url);
                        // Use the job ID to name the file locally
                        thumb = await TryDownloadRule34ThumbnailAsync(job.Url, job.Id);
                    }

                    if (job.Url.Contains("hanime.tv"))
                    {
                        title = ExtractHanimeTitleFromUrl(job.Url);
                        thumb = await TryGetHanimeThumbnail(job.Url);
                    }

                    if (job.Url.Contains("kemono.cr") || job.Url.Contains("kemono.su") || job.Url.Contains("kemono.cu") || job.Url.Contains("kemono.st"))
                    {
                        thumb = await GetKemonoThumbnailAsync(job.Url, _kemonoSession);
                    }

                    if (job.Url.Contains("coomer.st") || job.Url.Contains("coomer.su") || job.Url.Contains("coomer.cr") || job.Url.Contains("coomer.su"))
                    {
                        thumb = await GetCoomerThumbnailAsync(job.Url, _coomerSession);
                    }

                    if (job.Url.Contains("hentaidude.xxx"))
                    {
                        thumb = await TryGetHentaiDudeThumbnail(job.Url, _logger, _cfClearance, _mangaViewCookie, _HentaiDudeAgent);
                    }

                    if (job.Url.Contains("missav.ws"))
                    {
                        thumb = await TryDownloadMissavThumbnailAsync(job.Url, job.Id);
                    }

                    if (job.Url.Contains("bunkr.cr"))
                    {
                        title = await TryGetBunkrTitle(job.Url, _logger);
                        thumb = await TryGetBunkrThumbnail(job.Url, _logger);
                    }

                    if (job.Url.Contains("balbums.st"))
                    {
                        title = await TryGetBalbumsTitle(job.Url, _logger);
                        thumb = await TryGetBalbumsThumbnail(job.Url, _logger);
                    }

                    if (!string.IsNullOrWhiteSpace(title)) job.Filename = SharedScraperLogic.SanitizeFileName(title, _downloadPath);
                    if (!string.IsNullOrWhiteSpace(thumb)) job.ThumbnailUrl = thumb;
                }
                else
                {
                    _logger.LogWarning($"yt-dlp metadata fetch failed with exit code, still attempting to get thrid party video info {process.ExitCode}");
                    string thumb = null;
                    string title = null;

                    if (job.Url.Contains("rule34video.com"))
                    {
                        title = ExtractRule34VideoTitle(job.Url);
                        // Use the job ID to name the file locally
                        thumb = await TryDownloadRule34ThumbnailAsync(job.Url, job.Id);
                    }

                    if (job.Url.Contains("hanime.tv"))
                    {
                        title = ExtractHanimeTitleFromUrl(job.Url);
                        thumb = await TryGetHanimeThumbnail(job.Url);
                    }

                    if (job.Url.Contains("kemono.cr") || job.Url.Contains("kemono.su") || job.Url.Contains("kemono.cu") || job.Url.Contains("kemono.st"))
                    {
                        thumb = await GetKemonoThumbnailAsync(job.Url, _kemonoSession);
                    }

                    if (job.Url.Contains("coomer.st") || job.Url.Contains("coomer.su") || job.Url.Contains("coomer.cr") || job.Url.Contains("coomer.su"))
                    {
                        thumb = await GetCoomerThumbnailAsync(job.Url, _coomerSession);
                    }

                    if (job.Url.Contains("hentaidude.xxx"))
                    {
                        thumb = await TryGetHentaiDudeThumbnail(job.Url, _logger, _cfClearance, _mangaViewCookie, _HentaiDudeAgent);
                    }

                    if (job.Url.Contains("missav.ws"))
                    {
                        thumb = await TryDownloadMissavThumbnailAsync(job.Url, job.Id);
                    }

                    if (job.Url.Contains("bunkr.cr"))
                    {
                        title = await TryGetBunkrTitle(job.Url, _logger);
                        thumb = await TryGetBunkrThumbnail(job.Url, _logger);
                    }

                    if (job.Url.Contains("balbums.st"))
                    {
                        title = await TryGetBalbumsTitle(job.Url, _logger);
                        thumb = await TryGetBalbumsThumbnail(job.Url, _logger);
                    }

                    if (!string.IsNullOrWhiteSpace(title)) job.Filename = SharedScraperLogic.SanitizeFileName(title, _downloadPath);
                    if (!string.IsNullOrWhiteSpace(thumb)) job.ThumbnailUrl = thumb;
                    
                    _logger.LogInformation("Third Party Info Fetch Completed");
                }
            }
            catch (Exception e)
            { 
                _logger.LogError($"Error fetching metadata: {e.Message}");
            }
        }

        private async Task<bool> TryYtDlp(DownloadJob job, CancellationToken token)
        {
            int maxRetries = 3;
            for (int i = 1; i <= maxRetries; i++)
            {
                if (token.IsCancellationRequested) return false;

                job.Status = $"yt-dlp Attempt {i}/{maxRetries}";
                job.Progress = 0;

                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = "yt-dlp",
                        // --print after_move:filepath makes yt-dlp tell us exactly which file it saved
                        Arguments = $"--proxy socks5://127.0.0.1:9050 -N 4 -f \"bv*+ba/b\" --merge-output-format mp4 --print after_move:filepath --no-simulate --progress --newline -o \"{_downloadPath}/%(title)s.%(ext)s\" \"{job.Url}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    using var process = new Process { StartInfo = startInfo };
                    string savedPath = null;

                    process.OutputDataReceived += (sender, e) =>
                    {
                        if (string.IsNullOrEmpty(e.Data)) return;

                        var line = e.Data.Trim();
                        if (!line.StartsWith("[") && File.Exists(line)) savedPath = line;

                        var matchPct = Regex.Match(e.Data, @"\[download\]\s+(\d+\.?\d*)%");
                        if (matchPct.Success && double.TryParse(matchPct.Groups[1].Value, out double p))
                        {
                            job.Progress = p;
                            job.Status = $"Downloading";
                        }

                        var matchSpd = Regex.Match(e.Data, @"at\s+(\d+\.?\d*\w+/s)");
                        if (matchSpd.Success)
                        {
                            job.DownloadSpeed = matchSpd.Groups[1].Value;
                        }
                    };

                    process.Start();
                    process.BeginOutputReadLine();

                    await process.WaitForExitAsync(token);

                    if (process.ExitCode == 0)
                    {
                        if (savedPath == null || !File.Exists(savedPath))
                        {
                            _logger.LogWarning("yt-dlp finished without saving a file, treating it as failed.");
                            return false;
                        }

                        job.FinalFilePath = savedPath;
                        if (string.IsNullOrEmpty(job.Filename))
                            job.Filename = Path.GetFileNameWithoutExtension(savedPath);
                        return true;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }

                await Task.Delay(2000, token);
            }
            return false;
        }

        private async Task<string> TryDownloadMissavThumbnailAsync(string videoUrl, string jobId)
        {
            _logger.LogInformation("Missav Url Identified, Attempting to download preview image");

            // 1. Setup Local Directory
            string previewDir = Path.Combine(_env.WebRootPath, "PreviewImages");
            if (!Directory.Exists(previewDir)) Directory.CreateDirectory(previewDir);

            // 2. Resolve the remote cover URL via the javinfo CLI
            string remoteUrl = null;
            try
            {
                var resolver = new MissavThumbnailResolver(_javinfoApiKey, _logger, _env);
                remoteUrl = await resolver.TryGetMissavThumbnail(videoUrl);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error resolving Missav thumbnail URL: {ex.Message}");
            }

            if (string.IsNullOrEmpty(remoteUrl))
            {
                _logger.LogInformation("No cover URL resolved. Using default icon.");
                return "/favicon.ico";
            }

            // 3. Download it server-side. The browser can't hotlink this directly — the CDN
            //    rejects an off-origin Referer, and the asset may be unreachable from the
            //    client's network even when it resolves fine from inside the container.
            //    Tor first (matching the rest of the pipeline), then direct as a fallback.
            string localPath = await FetchMissavCoverAsync(remoteUrl, previewDir, jobId, useTor: true);
            if (localPath != null) return localPath;

            _logger.LogInformation("Tor fetch failed for cover image, retrying direct...");
            localPath = await FetchMissavCoverAsync(remoteUrl, previewDir, jobId, useTor: false);
            if (localPath != null) return localPath;

            // Absolute failsafe
            return "/favicon.ico";
        }

        private async Task<string> FetchMissavCoverAsync(string remoteUrl, string previewDir, string jobId, bool useTor)
        {
            try
            {
                HttpClientHandler handler;
                if (useTor)
                {
                    var proxy = new WebProxy("socks5://127.0.0.1:9050");
                    handler = new HttpClientHandler { Proxy = proxy };
                }
                else
                {
                    handler = new HttpClientHandler { UseProxy = false };
                }

                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

                var request = new HttpRequestMessage(HttpMethod.Get, remoteUrl);

                // Same headers the page itself would send when loading the poster.
                request.Headers.TryAddWithoutValidation("Referer", "https://missav.ws/");
                request.Headers.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/127.0.0.0 Safari/537.36");

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogInformation($"Cover fetch returned {(int)response.StatusCode} for {remoteUrl}");
                    return null;
                }

                // Guard against an XML error body being saved as a .jpg — an OSS NoSuchKey
                // response is a 404, but a proxy or block page may return 200 with HTML.
                string contentType = response.Content.Headers.ContentType?.MediaType;
                if (contentType != null && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation($"Cover fetch returned non-image content ({contentType}) for {remoteUrl}");
                    return null;
                }

                string extension = Path.GetExtension(new Uri(remoteUrl).AbsolutePath);
                if (string.IsNullOrEmpty(extension)) extension = ".jpg";

                string localFileName = $"{jobId}{extension}";
                string savePath = Path.Combine(previewDir, localFileName);

                using (var stream = await response.Content.ReadAsStreamAsync())
                using (var fileStream = new FileStream(savePath, FileMode.Create, FileAccess.Write))
                {
                    await stream.CopyToAsync(fileStream);
                }

                _logger.LogInformation($"Downloaded preview to {localFileName}");
                return $"/PreviewImages/{localFileName}";
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error downloading Missav thumbnail ({(useTor ? "Tor" : "direct")}): {ex.Message}");
                return null;
            }
        }

        public async Task<string> TryGetHanimeThumbnail(string videoUrl)
        {
            _logger.LogInformation("Hanime Url Identified, Attempting to find preview image");

            IBrowser browser = null;
            try
            {
                try
                {
                    await new BrowserFetcher().DownloadAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Error downloading browser binaries: {ex.Message}");
                    return null;
                }

                // Ensure browser is available
                _logger.LogInformation("Launching headless browser for thumbnail extraction...");

                // Launch a temporary headless browser
                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] {
                "--no-sandbox",
                "--disable-setuid-sandbox",
                "--disable-infobars",
                "--window-position=0,0",
                "--ignore-certificate-errors",
                "--ignore-certificate-errors-spki-list",
                "--user-agent=\"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36\""
                }
                });

                var page = await browser.NewPageAsync();

                // Optimize: Block images/fonts since we only need the HTML/CSS text
                await page.SetRequestInterceptionAsync(true);
                page.Request += async (sender, e) =>
                {
                    if (e.Request.ResourceType == ResourceType.Image ||
                        e.Request.ResourceType == ResourceType.Font ||
                        e.Request.ResourceType == ResourceType.StyleSheet)
                    {
                        await e.Request.AbortAsync();
                    }
                    else
                    {
                        await e.Request.ContinueAsync();
                    }
                };

                // Navigate
                await page.GoToAsync(videoUrl, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded } });
                _logger.LogInformation("Page loaded, extracting thumbnail URL...");
                // Extract the thumbnail URL from the computed style of the poster div
                var thumbnailUrl = await page.EvaluateFunctionAsync<string>(@"() => {
                    // Try the main player poster
                    let el = document.querySelector('.poster');
                    // Fallback to the cover image if poster is missing
                    if (!el) el = document.querySelector('.content__data__cover');
                    if (!el) return null;
                    // Get the background-image property https://example.com/img.jpg
                    const bg = el.style.backgroundImage || window.getComputedStyle(el).backgroundImage;
                    if (bg && bg.includes('url')) {
                        // Strip the url() wrapper and quotes
                        return bg.replace(/^url\(['""]?/, '').replace(/['""]?\)$/, '');
                    }
                    return null;
                }");
                _logger.LogInformation($"Extracted thumbnail URL: {thumbnailUrl}");
                await browser.CloseAsync();
                return thumbnailUrl;
            }
            catch
            {
                if (browser != null) await browser.CloseAsync();
                return null;
            }
        }

        public async Task<string> TryGetBunkrThumbnail(string videoUrl, ILogger logger)
        {
            // Implementation for fetching Bunkr thumbnail
            logger.LogInformation($"[Bunkr] Attempting to extract thumbnail");

            IBrowser browser = null;
            string thumbnailUrl = null;

            // Use default UA if not provided
            string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36";

            await new BrowserFetcher().DownloadAsync();
            browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                Headless = true,
                Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
            });

            try
            {
                try
                {
                    await new BrowserFetcher().DownloadAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError($"Error downloading browser binaries: {ex.Message}");
                    return null;
                }

                using (var page = await browser.NewPageAsync())
                {
                    await page.SetUserAgentAsync(UserAgent);

                    logger.LogInformation("[Bunkr] Navigating to page for thumbnail...");

                    await page.GoToAsync(videoUrl, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 30000
                    });

                    // 5. Check if blocked
                    string pageTitle = await page.GetTitleAsync();
                    if (pageTitle.Contains("Just a moment") || pageTitle.Contains("Attention Required"))
                    {
                        logger.LogError("[Bunkr] Cloudflare blocked thumbnail extraction.");
                        return null;
                    }

                    await page.WaitForFunctionAsync(@"() => {
const poster = document.querySelector('.plyr__poster');
                return poster && getComputedStyle(poster).backgroundImage.startsWith('url(');
                }", new WaitForFunctionOptions { Timeout = 10000 });

                    thumbnailUrl = await page.EvaluateFunctionAsync<string>(@"() => {
const poster = document.querySelector('.plyr__poster');
const match = poster && getComputedStyle(poster).backgroundImage.match(/^url\([""']?(.*?)[""']?\)$/);
                return match ? match[1] : '';
                }");
                }

                if (!string.IsNullOrEmpty(thumbnailUrl))
                {
                    logger.LogInformation($"[Bunkr] Extracted thumbnail URL: {thumbnailUrl}");
                }
                else
                {
                    logger.LogWarning("[Bunkr] Could not find a thumbnail in the page metadata.");
                }

                await browser.CloseAsync();
                return thumbnailUrl;
            }
            catch (Exception ex)
            {
                logger.LogError($"[Bunkr] Error extracting thumbnail: {ex.Message}");
                if (browser != null && !browser.IsClosed) await browser.CloseAsync();
                return null;
            }
        }

        public async Task<string> TryGetBunkrTitle(string videoUrl, ILogger logger)
        {
            // Implementation for fetching Bunkr thumbnail
            logger.LogInformation($"[Bunkr] Attempting to extract title");

            IBrowser browser = null;
            string title = null;

            // Use default UA if not provided
            string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36";

            await new BrowserFetcher().DownloadAsync();
            browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                Headless = true,
                Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
            });

            try
            {
                try
                {
                    await new BrowserFetcher().DownloadAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError($"Error downloading browser binaries: {ex.Message}");
                    return null;
                }

                using (var page = await browser.NewPageAsync())
                {
                    await page.SetUserAgentAsync(UserAgent);

                    logger.LogInformation("[Bunkr] Navigating to page for title...");

                    await page.GoToAsync(videoUrl, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 30000
                    });

                    // 5. Check if blocked
                    string pageTitle = await page.GetTitleAsync();
                    if (pageTitle.Contains("Just a moment") || pageTitle.Contains("Attention Required"))
                    {
                        logger.LogError("[Bunkr] Cloudflare blocked title extraction.");
                        return null;
                    }

                    await page.WaitForFunctionAsync(@"() => {
const poster = document.querySelector('.plyr__poster');
                return poster && getComputedStyle(poster).backgroundImage.startsWith('url(');
                }", new WaitForFunctionOptions { Timeout = 10000 });

                    title = await page.EvaluateFunctionAsync<string>(@"() => {
const heading = document.querySelector('h1.text-subs');
                return heading ? heading.textContent.trim() : '';
                }");
                }

                if (!string.IsNullOrEmpty(title))
                {
                    logger.LogInformation($"[Bunkr] Extracted title URL: {title}");
                }
                else
                {
                    logger.LogWarning("[Bunkr] Could not find a title in the page metadata.");
                }

                await browser.CloseAsync();
                return title;
            }
            catch (Exception ex)
            {
                logger.LogError($"[Bunkr] Error extracting title: {ex.Message}");
                if (browser != null && !browser.IsClosed) await browser.CloseAsync();
                return null;
            }
        }

        public async Task<string> TryGetBalbumsThumbnail(string videoUrl, ILogger logger)
        {
            // Implementation for fetching Balbums thumbnail
            logger.LogInformation($"[Balbums] Attempting to extract thumbnail");

            IBrowser browser = null;
            string thumbnailUrl = null;

            // Use default UA if not provided
            string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36";

            await new BrowserFetcher().DownloadAsync();
            browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                Headless = true,
                Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
            });

            try
            {
                try
                {
                    await new BrowserFetcher().DownloadAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError($"Error downloading browser binaries: {ex.Message}");
                    return null;
                }

                using (var page = await browser.NewPageAsync())
                {
                    await page.SetUserAgentAsync(UserAgent);

                    logger.LogInformation("[Balbums] Navigating to page for thumbnail...");

                    await page.GoToAsync(videoUrl, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 30000
                    });

                    // 5. Check if blocked
                    string pageTitle = await page.GetTitleAsync();
                    if (pageTitle.Contains("Just a moment") || pageTitle.Contains("Attention Required"))
                    {
                        logger.LogError("[Balbums] Cloudflare blocked thumbnail extraction.");
                        return null;
                    }

                    await page.WaitForFunctionAsync(@"() => {
const poster = document.querySelector('.plyr__poster');
                return poster && getComputedStyle(poster).backgroundImage.startsWith('url(');
                }", new WaitForFunctionOptions { Timeout = 10000 });

                    thumbnailUrl = await page.EvaluateFunctionAsync<string>(@"() => {
const poster = document.querySelector('.plyr__poster');
const match = poster && getComputedStyle(poster).backgroundImage.match(/^url\([""']?(.*?)[""']?\)$/);
                return match ? match[1] : '';
                }");
                }

                if (!string.IsNullOrEmpty(thumbnailUrl))
                {
                    logger.LogInformation($"[Balbums] Extracted thumbnail URL: {thumbnailUrl}");
                }
                else
                {
                    logger.LogWarning("[Balbums] Could not find a thumbnail in the page metadata.");
                }

                await browser.CloseAsync();
                return thumbnailUrl;
            }
            catch (Exception ex)
            {
                logger.LogError($"[Balbums] Error extracting thumbnail: {ex.Message}");
                if (browser != null && !browser.IsClosed) await browser.CloseAsync();
                return null;
            }
        }

        public async Task<string> TryGetBalbumsTitle(string videoUrl, ILogger logger)
        {
            // Implementation for fetching Bunkr thumbnail
            logger.LogInformation($"[Balbums] Attempting to extract title");

            IBrowser browser = null;
            string title = null;

            // Use default UA if not provided
            string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36";

            await new BrowserFetcher().DownloadAsync();
            browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                Headless = true,
                Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
            });

            try
            {
                try
                {
                    await new BrowserFetcher().DownloadAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError($"Error downloading browser binaries: {ex.Message}");
                    return null;
                }

                using (var page = await browser.NewPageAsync())
                {
                    await page.SetUserAgentAsync(UserAgent);

                    logger.LogInformation("[Balbums] Navigating to page for title...");

                    await page.GoToAsync(videoUrl, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 30000
                    });

                    // 5. Check if blocked
                    string pageTitle = await page.GetTitleAsync();
                    if (pageTitle.Contains("Just a moment") || pageTitle.Contains("Attention Required"))
                    {
                        logger.LogError("[Balbums] Cloudflare blocked title extraction.");
                        return null;
                    }

                    await page.WaitForFunctionAsync(@"() => {
const poster = document.querySelector('.plyr__poster');
                return poster && getComputedStyle(poster).backgroundImage.startsWith('url(');
                }", new WaitForFunctionOptions { Timeout = 10000 });

                    title = await page.EvaluateFunctionAsync<string>(@"() => {
const heading = document.querySelector('h1.text-subs');
                return heading ? heading.textContent.trim() : '';
                }");
                }

                if (!string.IsNullOrEmpty(title))
                {
                    logger.LogInformation($"[Balbums] Extracted title URL: {title}");
                }
                else
                {
                    logger.LogWarning("[Balbums] Could not find a title in the page metadata.");
                }

                await browser.CloseAsync();
                return title;
            }
            catch (Exception ex)
            {
                logger.LogError($"[Balbums] Error extracting title: {ex.Message}");
                if (browser != null && !browser.IsClosed) await browser.CloseAsync();
                return null;
            }
        }

        public string ExtractHanimeTitleFromUrl(string url)
        {
            try
            {
                // 1. Parse the URL
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                {
                    return "Unknown_Hanime_Video";
                }

                // 2. Get the last segment (e.g., "tamashii-insert-2")
                // uri.Segments returns parts like ["/", "videos/", "hentai/", "tamashii-insert-2"]
                string slug = uri.Segments.Last().Trim('/');

                // 3. Format it: Replace dashes with spaces and Title Case it
                // "tamashii-insert-2" -> "Tamashii Insert 2"
                string title = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(slug.Replace("-", " "));

                return title;
            }
            catch
            {
                return "Unknown_Hanime_Video";
            }
        }

        private async Task<string> TryDownloadRule34ThumbnailAsync(string videoUrl, string jobId)
        {
            _logger.LogInformation("Rule34Video Url Identified, Attempting to download preview image");

            // 1. Setup Local Directory
            string previewDir = Path.Combine(_env.WebRootPath, "PreviewImages");
            if (!Directory.Exists(previewDir)) Directory.CreateDirectory(previewDir);

            // 2. Prepare Default Fallback
            string defaultRemote = "https://rule34video.com/favicon.ico";

            // 3. Extract ID and Calculate Group
            long id = 0;
            long groupId = 0;
            string baseUrl = null;

            var match = Regex.Match(videoUrl, @"/video/(\d+)");
            if (match.Success && long.TryParse(match.Groups[1].Value, out id))
            {
                groupId = (id / 1000) * 1000;
                baseUrl = $"https://rule34video.com/contents/videos_screenshots/{groupId}/{id}";
            }
            else
            {
                _logger.LogInformation($"Failed to extract ID. Using default icon.");
            }

            // add as a last candidate (the page's own JSON-LD thumbnail uses this name):
            string[] suffixes =
            {
                "preview_720p.mp4.jpg",
                "preview_1080p.mp4.jpg",
                "preview_480p.mp4.jpg",
                "preview_360p.mp4.jpg",
                "preview.mp4.jpg",
                "preview.jpg"
            };

            // 4. Configure Tor Proxy Client
            try
            {
                var proxy = new WebProxy("socks5://127.0.0.1:9050");
                var handler = new HttpClientHandler { Proxy = proxy };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

                // after creating the client:
                client.DefaultRequestHeaders.UserAgent.ParseAdd(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Referrer = new Uri(videoUrl);

                // A. Try specific previews if we have an ID
                if (baseUrl != null)
                {
                    foreach (var suffix in suffixes)
                    {
                        string candidateUrl = $"{baseUrl}/{suffix}";
                        try
                        {
                            var request = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

                            if (response.IsSuccessStatusCode)
                            {
                                // Found valid image! Download it.
                                string extension = ".jpg";
                                string localFileName = $"{jobId}{extension}";
                                string savePath = Path.Combine(previewDir, localFileName);

                                using (var stream = await response.Content.ReadAsStreamAsync())
                                using (var fileStream = new FileStream(savePath, FileMode.Create, FileAccess.Write))
                                {
                                    await stream.CopyToAsync(fileStream);
                                }

                                _logger.LogInformation($"Downloaded preview to {localFileName}");
                                return $"/PreviewImages/{localFileName}";
                            }
                            else _logger.LogWarning($"Preview candidate {candidateUrl} returned {(int)response.StatusCode}");
                        }
                        catch { /* Try next suffix */ }
                    }
                }

                // B. Fallback: Download the favicon
                _logger.LogInformation("Downloading default favicon...");
                using var icoResponse = await client.GetAsync(defaultRemote);
                if (icoResponse.IsSuccessStatusCode)
                {
                    string localFileName = $"{jobId}.ico";
                    string savePath = Path.Combine(previewDir, localFileName);

                    using (var stream = await icoResponse.Content.ReadAsStreamAsync())
                    using (var fileStream = new FileStream(savePath, FileMode.Create, FileAccess.Write))
                    {
                        await stream.CopyToAsync(fileStream);
                    }
                    return $"/PreviewImages/{localFileName}";
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error downloading Rule34 thumbnail via Tor: {ex.Message}");
            }

            // Absolute failsafe if Tor fails entirely
            return "/favicon.ico";
        }

        private string ExtractRule34VideoTitle(string url)
        {
            return url.Split('/').ElementAtOrDefault(5)?.Replace("-", " ") ?? "Unknown_Rule34_Video";
        }

        private async Task<string> GetKemonoThumbnailAsync(string url, string sessionCookie)
        {
            _logger.LogInformation("Launching standalone Puppeteer instance for Kemono (First File Mode)");
            IBrowser browser = null;

            try
            {
                await new BrowserFetcher().DownloadAsync();
                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
                });

                using (var page = await browser.NewPageAsync())
                {
                    await page.SetUserAgentAsync("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");

                    if (!string.IsNullOrWhiteSpace(sessionCookie))
                    {
                        await page.SetCookieAsync(new CookieParam
                        {
                            Name = "session",
                            Value = sessionCookie,
                            Domain = ".kemono.cr",
                            Path = "/",
                            Secure = true
                        });
                    }

                    // Using Networkidle2 ensures the dynamic 'post__files' section has likely loaded
                    await page.GoToAsync(url, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.Networkidle2 } });

                    // Ensure the container exists before querying
                    try { await page.WaitForSelectorAsync(".post__files", new WaitForSelectorOptions { Timeout = 5000 }); }
                    catch { _logger.LogWarning("Post files container not found within timeout."); }

                    string thumbnailSource = await page.EvaluateFunctionAsync<string>(@"() => {
                // Select the first image found specifically within the post__files container
                const firstImg = document.querySelector('.post__files .fileThumb img');
                
                if (firstImg) {
                    // Return src or data-src (data-src is often used for lazy loading)
                    return firstImg.getAttribute('src') || firstImg.getAttribute('data-src');
                }
                return null;
            }");

                    if (!string.IsNullOrEmpty(thumbnailSource))
                    {
                        if (thumbnailSource.StartsWith("//")) thumbnailSource = "https:" + thumbnailSource;
                        _logger.LogInformation($"First file thumbnail found: {thumbnailSource}");
                        return thumbnailSource;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Kemono DOM Extraction Error: {ex.Message}");
            }
            finally { if (browser != null) await browser.CloseAsync(); }

            return "https://kemono.cr/assets/favicon-CPB6l7kH.ico";
        }

        private async Task<string> GetCoomerThumbnailAsync(string url, string sessionCookie)
        {
            _logger.LogInformation("Launching standalone Puppeteer instance for Coomer (First File Mode)");
            IBrowser browser = null;

            try
            {
                await new BrowserFetcher().DownloadAsync();
                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
                });

                using (var page = await browser.NewPageAsync())
                {
                    await page.SetUserAgentAsync("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");

                    if (!string.IsNullOrWhiteSpace(sessionCookie))
                    {
                        await page.SetCookieAsync(new CookieParam
                        {
                            Name = "session",
                            Value = sessionCookie,
                            Domain = ".coomer.st",
                            Path = "/",
                            Secure = true
                        });
                    }

                    await page.GoToAsync(url, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.Networkidle2 } });

                    try { await page.WaitForSelectorAsync(".post__files", new WaitForSelectorOptions { Timeout = 5000 }); }
                    catch { _logger.LogWarning("Coomer post files container not found."); }

                    string thumbnailSource = await page.EvaluateFunctionAsync<string>(@"() => {
                const firstImg = document.querySelector('.post__files .fileThumb img');
                if (firstImg) {
                    return firstImg.getAttribute('src') || firstImg.getAttribute('data-src');
                }
                return null;
            }");

                    if (!string.IsNullOrEmpty(thumbnailSource))
                    {
                        if (thumbnailSource.StartsWith("//")) thumbnailSource = "https:" + thumbnailSource;
                        _logger.LogInformation($"First file thumbnail found: {thumbnailSource}");
                        return thumbnailSource;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Coomer DOM Extraction Error: {ex.Message}");
            }
            finally { if (browser != null) await browser.CloseAsync(); }

            return "https://coomer.st/assets/favicon-CPB6l7kH.ico";
        }

        public async Task<string> TryGetHentaiDudeThumbnail(string videoUrl, ILogger logger, string cfClearance = "", string mangaViewCookie = "", string userAgent = "")
        {
            logger.LogInformation($"[HentaiDude] Attempting to extract thumbnail for: {videoUrl}");

            IBrowser browser = null;
            string thumbnailUrl = null;

            // Use default UA if not provided
            string finalUserAgent = !string.IsNullOrEmpty(userAgent)
                ? userAgent
                : "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36";

            try
            {
                // 1. Setup Stealth (Required for Cloudflare)
                var extra = new PuppeteerExtra();
                extra.Use(new StealthPlugin());

                try
                {
                    await new BrowserFetcher().DownloadAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError($"Error downloading browser binaries: {ex.Message}");
                    return null;
                }

                // 2. Launch Browser
                browser = await extra.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] {
                "--no-sandbox",
                "--disable-setuid-sandbox",
                "--disable-blink-features=AutomationControlled",
                "--disable-infobars",
                "--window-position=0,0",
                "--ignore-certificate-errors",
                "--ignore-certificate-errors-spki-list"
            }
                });

                using (var page = await browser.NewPageAsync())
                {
                    // 3. Set User Agent
                    await page.SetUserAgentAsync(finalUserAgent);

                    // 4. Set Cookies
                    if (!string.IsNullOrEmpty(cfClearance) || !string.IsNullOrEmpty(mangaViewCookie))
                    {
                        var targetUri = new Uri(videoUrl);
                        string domain = targetUri.Host;

                        if (!string.IsNullOrWhiteSpace(cfClearance))
                        {
                            await page.SetCookieAsync(new CookieParam { Name = "cf_clearance", Value = cfClearance, Domain = domain, Path = "/" });
                        }

                        if (!string.IsNullOrWhiteSpace(mangaViewCookie))
                        {
                            string cookieName = "manga_view_cookie";
                            string cookieValue = mangaViewCookie;
                            if (mangaViewCookie.Contains("="))
                            {
                                var parts = mangaViewCookie.Split(new[] { '=' }, 2);
                                cookieName = parts[0].Trim();
                                cookieValue = parts[1].Trim();
                            }
                            await page.SetCookieAsync(new CookieParam { Name = cookieName, Value = cookieValue, Domain = domain, Path = "/" });
                        }
                    }

                    logger.LogInformation("[HentaiDude] Navigating to page for thumbnail...");

                    await page.GoToAsync(videoUrl, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 30000
                    });

                    // 5. Check if blocked
                    string pageTitle = await page.GetTitleAsync();
                    if (pageTitle.Contains("Just a moment") || pageTitle.Contains("Attention Required"))
                    {
                        logger.LogError("[HentaiDude] Cloudflare blocked thumbnail extraction.");
                        return null;
                    }

                    // 6. Extract URL (Priority: OpenGraph -> Twitter -> Schema -> Player Poster)
                    thumbnailUrl = await page.EvaluateFunctionAsync<string>(@"() => {
                let el = document.querySelector('meta[property=""og:image""]');
                if (el && el.content) return el.content;

                el = document.querySelector('meta[name=""twitter:image""]');
                if (el && el.content) return el.content;

                el = document.querySelector('meta[itemprop=""image""]');
                if (el && el.content) return el.content;

                el = document.querySelector('video#video-player');
                if (el && el.getAttribute('poster')) return el.getAttribute('poster');

                return null;
            }");
                }

                if (!string.IsNullOrEmpty(thumbnailUrl))
                {
                    logger.LogInformation($"[HentaiDude] Extracted thumbnail URL: {thumbnailUrl}");
                }
                else
                {
                    logger.LogWarning("[HentaiDude] Could not find a thumbnail in the page metadata.");
                }

                await browser.CloseAsync();
                return thumbnailUrl;
            }
            catch (Exception ex)
            {
                logger.LogError($"[HentaiDude] Error extracting thumbnail: {ex.Message}");
                if (browser != null && !browser.IsClosed) await browser.CloseAsync();
                return null;
            }
        }

        private void LoadLegacyConfig()
        {
            try
            {
                if (File.Exists(_configPath))
                {
                    var lines = File.ReadAllLines(_configPath);
                    foreach (var line in lines)
                    {
                        var trimmed = line.Trim();
                        if (trimmed.StartsWith("PHPSESSID=")) _phpSessId = trimmed.Substring(10).Trim();
                        if (trimmed.StartsWith("EPRNS=")) _eprns = trimmed.Substring(6).Trim();
                        if (trimmed.StartsWith("COOMER_SESSION=")) _coomerSession = trimmed.Substring(15).Trim();
                        if (trimmed.StartsWith("KEMONO_SESSION=")) _kemonoSession = trimmed.Substring(15).Trim();
                        if (trimmed.StartsWith("CF_CLEARANCE=")) _cfClearance = trimmed.Substring(13).Trim();
                        if (trimmed.StartsWith("MANGAVIEW_COOKIE=")) _mangaViewCookie = trimmed.Substring(17).Trim();
                        if (trimmed.StartsWith("HENTAI_DUDE_AGENT=")) _HentaiDudeAgent = trimmed.Substring(18).Trim();
                        if (trimmed.StartsWith("RULE34_USER_ID=")) _rule34UserID = trimmed.Substring(15).Trim();
                        if (trimmed.StartsWith("RULE34_API_KEY=")) _rule34APIKey = trimmed.Substring(15).Trim();
                        if (trimmed.StartsWith("REDDIT_COOKIE=")) _redditCookie = trimmed.Substring(14).Trim();
                        if (trimmed.StartsWith("jvi_APIKEY=")) _javinfoApiKey = trimmed.Substring(11).Trim();
                        if (trimmed.StartsWith("Pawchive_SESSION=")) _pawchiveSession = trimmed.Substring(17).Trim();
                        if (trimmed.StartsWith("PORNHUB_COOKIES=")) _pornhubCookies = trimmed.Substring(16).Trim();
                    }
                }
            }
            catch { }
        }
    }
}