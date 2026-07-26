using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using System.Text.RegularExpressions;

namespace Siphon.Services.LegacyDownloaders.Video
{
    public class CoomerFansDownloader
    {
        private string _downloadPath;
        private string _url;
        private DownloadJob _job;
        private string _sessionCookie;
        private readonly ILogger _logger;
        private readonly IWebHostEnvironment _env;

        public CoomerFansDownloader(string path, string url, DownloadJob job, string sessionCookie, ILogger logger, IWebHostEnvironment env)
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
            _job.Status = "Initializing CoomerFans Browser...";

            if (!_url.Contains("coomerfans.com/p/"))
                throw new Exception("Invalid URL. Must be a specific post link.");

            string[] videoUrls = null;
            string pageTitle = "CoomerFans_Video";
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
                    await page.SetUserAgentAsync("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36");

                    if (!string.IsNullOrWhiteSpace(_sessionCookie))
                    {
                        var uri = new Uri(_url);
                        var domain = uri.Host;

                        await page.SetCookieAsync(new CookieParam
                        {
                            Name = "session", // Assuming standard session naming, adjust if CoomerFans uses a different auth cookie name
                            Value = _sessionCookie,
                            Domain = $".{domain}",
                            Path = "/",
                            Secure = true,
                            SameSite = SameSite.Lax
                        });
                    }

                    _job.Status = "Loading page...";
                    // Use Networkidle2 to ensure any dynamically loaded media files appear in the DOM
                    await page.GoToAsync(_url, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.Networkidle2 } });

                    _job.Status = "Extracting metadata...";

                    // Extract the title
                    pageTitle = await page.EvaluateFunctionAsync<string>(@"() => {
                        let h1 = document.querySelector('h1');
                        if (h1 && h1.innerText) return h1.innerText;
                        return document.title;
                    }");

                    // Extract video sources
                    videoUrls = await page.EvaluateFunctionAsync<string[]>(@"() => {
                        let urls = [];
                        
                        // 1. Native Video elements
                        const videoSources = document.querySelectorAll('video source, video');
                        videoSources.forEach(source => {
                            if (source.src) urls.push(source.src);
                        });

                        // 2. Direct anchor links (fallback for attachments)
                        const links = document.querySelectorAll('a');
                        links.forEach(a => {
                            if (a.href && (a.href.toLowerCase().includes('.mp4') || 
                                           a.href.toLowerCase().includes('.m4v') || 
                                           a.href.toLowerCase().includes('.webm') || 
                                           a.href.toLowerCase().includes('.mkv'))) {
                                urls.push(a.href);
                            }
                        });

                        return [...new Set(urls)];
                    }");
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

            if (videoUrls == null || videoUrls.Length == 0)
                throw new Exception("No video files found on this post.");

            var videosToDownload = new List<(string Path, string Name)>();

            foreach (var vUrl in videoUrls)
            {
                videosToDownload.Add((vUrl, pageTitle));
            }

            int count = 1;
            int total = videosToDownload.Count;

            string mainFileName = "";

            foreach (var video in videosToDownload)
            {
                token.ThrowIfCancellationRequested();

                string downloadUrl = video.Path;
                string rawFileName = video.Name;

                // Fallback: If title couldn't be parsed
                if (string.IsNullOrWhiteSpace(rawFileName))
                {
                    rawFileName = $"{_job.Url.Split('/').LastOrDefault()}";
                }

                string ext = ".mp4";
                string rawExt = Path.GetExtension(new Uri(downloadUrl).LocalPath);

                if (!string.IsNullOrEmpty(rawExt) && IsVideo(rawExt))
                {
                    ext = rawExt;
                }

                string nameWithoutExt = rawFileName;

                if (total > 1)
                {
                    nameWithoutExt = $"{nameWithoutExt}_{count}";
                }

                string cleanName = SharedScraperLogic.SanitizeFileName(nameWithoutExt, _downloadPath);

                string finalFileName = $"{cleanName}{ext}";
                string fullFilePath = Path.Combine(_downloadPath, finalFileName);

                _job.Filename = cleanName;
                _job.FinalFilePath = fullFilePath;
                _job.Status = (total > 1) ? $"Downloading {count}/{total}: {cleanName}" : $"Downloading: {cleanName}";

                if (count == 1)
                {
                    mainFileName = cleanName;
                }

                try
                {
                    await SharedScraperLogic.DownloadWithProgressAsync(downloadUrl, fullFilePath, _url, cleanName, 1, _job, token);
                    _logger.LogInformation($"Downloaded file {count}/{total}: {finalFileName}");

                    if (!ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation($"Converting {finalFileName} to MP4 format...");
                        string newPath = await SharedScraperLogic.ConvertToMp4Async(fullFilePath, _job, token, _env);
                        _job.FinalFilePath = newPath;
                    }
                }
                catch (Exception ex)
                {
                    _job.Status = $"Failed file {count}: {ex.Message}";
                    await Task.Delay(2000, token);
                }

                AddURLToPendingFiles(cleanName, _url);
                count++;
            }
        }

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
            // Split out query string to safely check extension (.mp4?hash=123)
            string cleanPath = path.Split('?')[0];
            string ext = Path.GetExtension(cleanPath).ToLower();
            return ext == ".mp4" || ext == ".m4v" || ext == ".mov" || ext == ".webm" || ext == ".mkv";
        }
    }
}