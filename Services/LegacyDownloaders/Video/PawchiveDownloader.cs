using PuppeteerSharp;
using System.Text.Json.Nodes;

namespace Siphon.Services.LegacyDownloaders.Video
{
    public class PawchiveDownloader
    {
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        private const string Proxy = Siphon.Services.Vpn.VpnService.PawchiveProxy;

        private readonly string _downloadPath;
        private readonly string _url;
        private readonly DownloadJob _job;
        private readonly string _sessionCookie;
        private readonly ILogger _logger;
        private readonly IWebHostEnvironment _env;

        public PawchiveDownloader(string path, string url, DownloadJob job, string sessionCookie, ILogger logger, IWebHostEnvironment env)
        {
            _downloadPath = path;
            _url = url;
            _job = job;
            _sessionCookie = sessionCookie;
            _logger = logger;
            _env = env;
        }

        public async Task Download(CancellationToken token)
        {
            _job.Status = "Initializing Pawchive Browser...";

            if (!_url.Contains("/post/"))
                throw new Exception("Invalid URL. Must be a specific post link.");

            var siteHost = new Uri(_url).Host;
            var fileLinks = new List<string>();
            string cookieHeader = null;

            JsonNode rootNode = null;
            IBrowser browser = null;

            try
            {
                await new BrowserFetcher().DownloadAsync();

                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[]
                    {
                        "--no-sandbox",
                        "--disable-setuid-sandbox",
                        $"--proxy-server={Proxy}"
                    }
                });

                using (var page = await browser.NewPageAsync())
                {
                    await page.SetUserAgentAsync(UserAgent);

                    if (!string.IsNullOrWhiteSpace(_sessionCookie))
                    {
                        await page.SetCookieAsync(new CookieParam
                        {
                            Name = "session",
                            Value = _sessionCookie,
                            Domain = $".{siteHost}",
                            Path = "/",
                            Secure = true,
                            SameSite = SameSite.Lax
                        });
                    }

                    _job.Status = "Loading page...";
                    await page.GoToAsync(_url, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 60000
                    });

                    _job.Status = "Extracting metadata...";

                    string jsonContent = await page.EvaluateFunctionAsync<string>(@"async () => {
                        const apiPath = '/api/v1' + window.location.pathname;
                        const apiUrl = window.location.origin + apiPath;

                        const response = await fetch(apiUrl);
                        if (!response.ok) throw new Error('API Error: ' + response.status);
                        return await response.text();
                    }");

                    if (string.IsNullOrWhiteSpace(jsonContent) || !jsonContent.Trim().StartsWith("{"))
                        throw new Exception("Invalid JSON content returned from in-page fetch.");

                    rootNode = JsonNode.Parse(jsonContent);

                    // The page's own links carry the right server (n1, n3...) and the /data prefix
                    try
                    {
                        await page.WaitForSelectorAsync("a[href*='/data/'], video[src*='/data/'], source[src*='/data/']",
                            new WaitForSelectorOptions { Timeout = 15000 });
                    }
                    catch { /* not rendered in time, the fallback URL is used */ }

                    var found = await page.EvaluateFunctionAsync<string[]>(@"() =>
                        Array.from(document.querySelectorAll('a[href], video[src], source[src]'))
                            .map(e => e.href || e.src)
                            .filter(u => u && u.includes('/data/'))");

                    // Only Pawchive hosts, so your session cookie never goes anywhere else
                    fileLinks = found.Where(u => IsSiteUrl(u, siteHost)).Distinct().ToList();
                    _logger.LogInformation("Pawchive: found {Count} file link(s) on the page", fileLinks.Count);

                    var cookies = await page.GetCookiesAsync(fileLinks.Prepend(_url).ToArray());
                    cookieHeader = string.Join("; ", cookies.GroupBy(c => c.Name).Select(g => $"{g.Key}={g.First().Value}"));
                }
            }
            catch (Exception ex)
            {
                throw new Exception($"Browser Error: {ex.Message}");
            }
            finally
            {
                if (browser != null) await browser.CloseAsync();
            }

            token.ThrowIfCancellationRequested();

            if (rootNode == null) throw new Exception("API returned empty data.");

            var videosToDownload = new List<(string Path, string Name)>();

            var mainFile = rootNode["file"];
            if (mainFile != null && mainFile["path"] != null)
            {
                string path = mainFile["path"].ToString();
                string name = mainFile["name"]?.ToString();
                if (IsVideo(path))
                {
                    videosToDownload.Add((path, name));
                }
            }

            var attachments = rootNode["attachments"]?.AsArray();
            if (attachments != null)
            {
                foreach (var att in attachments)
                {
                    string path = att["path"]?.ToString();
                    string name = att["name"]?.ToString();

                    if (!string.IsNullOrEmpty(path) && IsVideo(path))
                    {
                        if (!videosToDownload.Any(v => v.Path == path))
                        {
                            videosToDownload.Add((path, name));
                        }
                    }
                }
            }

            if (videosToDownload.Count == 0) throw new Exception("No video files found.");

            int count = 1;
            int total = videosToDownload.Count;
            int succeeded = 0;
            string lastError = "";

            var baseUri = new Uri(_url);
            string downloadBase = $"{baseUri.Scheme}://{baseUri.Host}";

            foreach (var video in videosToDownload)
            {
                token.ThrowIfCancellationRequested();

                if (video.Name?.Contains(".gif") == true)
                {
                    continue;
                }

                // Prefer the link from the page; otherwise build one with the /data prefix
                string filePath = video.Path.Split('?')[0];
                string dataPath = video.Path.StartsWith("/data/") ? video.Path : "/data" + video.Path;

                string downloadUrl = video.Path.StartsWith("http")
                    ? video.Path
                    : fileLinks.FirstOrDefault(l => l.Split('?')[0].EndsWith(filePath)) ?? $"{downloadBase}{dataPath}";

                string rawFileName = video.Name;

                // Fallback to ?f= parameter
                if (string.IsNullOrWhiteSpace(rawFileName) && downloadUrl.Contains("?f="))
                {
                    var parts = downloadUrl.Split("?f=");
                    if (parts.Length > 1) rawFileName = parts[1];
                }

                // Fallback to URL path hash
                if (string.IsNullOrWhiteSpace(rawFileName))
                {
                    rawFileName = Path.GetFileName(new Uri(downloadUrl).LocalPath);
                }

                string ext = Path.GetExtension(rawFileName);
                if (string.IsNullOrEmpty(ext)) ext = ".mp4";

                // Name without its extension, so we don't end up with "clip.mp4.mp4"
                string nameWithoutExt = Path.GetFileNameWithoutExtension(rawFileName);

                if (total > 1 && videosToDownload.Count(v => v.Name == video.Name) > 1)
                {
                    nameWithoutExt = $"{nameWithoutExt}_{count}";
                }

                if (string.IsNullOrWhiteSpace(nameWithoutExt))
                {
                    nameWithoutExt = $"{_job.Url.Split('/').LastOrDefault()}";
                }

                string cleanName = SharedScraperLogic.SanitizeFileName(nameWithoutExt, _downloadPath);

                // Fallback if the name in the post isn't compatible with the downloader; the post id is an int so it will be
                if (cleanName.ToLower() == "mp4" || cleanName.ToLower() == "mp4.mp4")
                {
                    cleanName = count > 1
                        ? $"{_job.Url.Split('/').LastOrDefault()}_{count}"
                        : $"{_job.Url.Split('/').LastOrDefault()}";
                }

                string finalFileName = $"{cleanName}{ext}";
                string fullFilePath = Path.Combine(_downloadPath, finalFileName);

                _job.Filename = cleanName;
                _job.FinalFilePath = fullFilePath;
                _job.Status = (total > 1) ? $"Downloading {count}/{total}: {cleanName}" : $"Downloading: {cleanName}";

                try
                {
                    _logger.LogInformation("Pawchive: downloading {Url}", downloadUrl);
                    await DownloadWithBrowserAsync(downloadUrl, fullFilePath, token);
                    succeeded++;
                    _logger.LogInformation($"Downloaded file {count}/{total}: {finalFileName}");
                    AddURLToPendingFiles(cleanName, _url);

                    if (!ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation($"Converting {finalFileName} to MP4 format...");
                        // This handles the conversion and deletes the old file
                        string newPath = await SharedScraperLogic.ConvertToMp4Async(fullFilePath, _job, token, _env);
                        _job.FinalFilePath = newPath;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    _logger.LogError(ex, "Pawchive: file {Count}/{Total} failed: {Url}", count, total, downloadUrl);
                    _job.Status = $"Failed file {count}: {ex.Message}";
                    await Task.Delay(2000, token);
                }
                count++;
            }

            // Nothing downloaded: fail the job so the Universal fallback can take over
            if (succeeded == 0)
                throw new Exception($"All video downloads failed. {lastError}");
        }

        private static bool IsSiteUrl(string url, string siteHost) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Host == siteHost || uri.Host.EndsWith("." + siteHost));

        private void AddURLToPendingFiles(string fileName, string url)
        {
            _logger.LogInformation($"Adding URL to pending files: {url} for file: {fileName}");
            string pendingFilePath = Path.Combine(_env.WebRootPath, "Lookups", "PendingFileURLs.json");
            var pendingFiles = new PendingVideoUrlContainer();

            if (!File.Exists(pendingFilePath))
            {
                pendingFiles.Urls.Add(fileName, url);
            }
            else
            {
                pendingFiles = JsonHandler.DeserializeJsonFile<PendingVideoUrlContainer>(pendingFilePath);

                if (!pendingFiles.Urls.ContainsKey(fileName))
                {
                    pendingFiles.Urls.Add(fileName, url);
                }
            }

            JsonHandler.SerializeJsonFile(pendingFilePath, pendingFiles);
        }

        private bool IsVideo(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string cleanPath = path.Split('?')[0];
            string ext = Path.GetExtension(cleanPath).ToLower();
            return ext == ".mp4" || ext == ".m4v" || ext == ".mov" || ext == ".webm" || ext == ".mkv";
        }

        // Downloads the file with Chromium itself, by clicking the link on the post page
        private async Task DownloadWithBrowserAsync(string fileUrl, string destPath, CancellationToken token)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "pawchive-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            IBrowser browser = null;

            try
            {
                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox",
                        $"--proxy-server={Proxy}"
                    }
                });

                var page = await browser.NewPageAsync();
                await page.SetUserAgentAsync(UserAgent);

                if (!string.IsNullOrWhiteSpace(_sessionCookie))
                {
                    await page.SetCookieAsync(new CookieParam
                    {
                        Name = "session",
                        Value = _sessionCookie,
                        Domain = $".{new Uri(_url).Host}",
                        Path = "/",
                        Secure = true,
                        SameSite = SameSite.Lax
                    });
                }

                int status = 0;
                long expected = 0;
                page.Response += (s, e) =>
                {
                    if (e.Response.Url != fileUrl) return;
                    status = (int)e.Response.Status;
                    if (e.Response.Headers.TryGetValue("content-length", out var len)) long.TryParse(len, out expected);
                    _logger.LogInformation("Pawchive: browser got HTTP {Status} for the file", status);
                };

                await page.GoToAsync(_url, new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                    Timeout = 60000
                });

                var cdp = await page.Target.CreateCDPSessionAsync();
                await cdp.SendAsync("Browser.setDownloadBehavior", new { behavior = "allow", downloadPath = tempDir });

                await page.EvaluateFunctionAsync(@"url => {
            let a = Array.from(document.querySelectorAll('a[href]')).find(x => x.href === url);
            if (!a) { a = document.createElement('a'); a.href = url; a.download = ''; document.body.appendChild(a); }
            a.removeAttribute('target');
            a.click();
        }", fileUrl);

                var started = DateTime.UtcNow;
                var lastChange = DateTime.UtcNow;
                long lastSize = 0;

                while (true)
                {
                    await Task.Delay(1000, token);

                    if (status >= 400) throw new Exception($"Browser was refused too: HTTP {status}");

                    var files = new DirectoryInfo(tempDir).GetFiles();
                    var partial = files.FirstOrDefault(f => f.Name.EndsWith(".crdownload"));
                    var done = files.FirstOrDefault(f => !f.Name.StartsWith(".") && !f.Name.EndsWith(".crdownload") && f.Length > 0);

                    if (done != null && partial == null)
                    {
                        File.Move(done.FullName, destPath, true);
                        _job.Progress = 100;
                        return;
                    }

                    long size = partial?.Length ?? 0;
                    if (size != lastSize)
                    {
                        _job.DownloadSpeed = $"{Math.Max(0, size - lastSize) / 1024.0 / 1024.0:0.0} MB/s";
                        if (expected > 0) _job.Progress = Math.Min(100, (double)size / expected * 100);
                        _job.Status = $"Downloading {size / 1024.0 / 1024.0:0.0} MB";
                        lastSize = size;
                        lastChange = DateTime.UtcNow;
                    }

                    if (files.Length == 0 && DateTime.UtcNow - started > TimeSpan.FromSeconds(60))
                        throw new Exception($"Browser never started the download (HTTP {status}).");

                    if (DateTime.UtcNow - lastChange > TimeSpan.FromMinutes(3))
                        throw new Exception("Browser download stalled.");
                }
            }
            finally
            {
                if (browser != null) await browser.CloseAsync();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}