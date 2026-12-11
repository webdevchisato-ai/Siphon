using PuppeteerSharp;
using System.Net.Http.Headers;

namespace Siphon.Services.LegacyDownloaders.Video
{
    public class BalbumsDownloader
    {
        private readonly string _downloadPath;
        private readonly string _url;
        private readonly DownloadJob _job;
        private const string ProxyUrl = "socks5://127.0.0.1:9050";

        public BalbumsDownloader(string downloadPath, string url, DownloadJob job)
        {
            _downloadPath = downloadPath;
            _url = url;
            _job = job;
        }

        public async Task Download(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (!Uri.TryCreate(_url, UriKind.Absolute, out var sourceUri) || !IsBalbumsHost(sourceUri.Host))
                throw new ArgumentException("The URL must point to balbums.st.", nameof(_url));

            IBrowser? browser = null;
            try
            {
                _job.Status = "Initializing Balbums Browser...";
                await new BrowserFetcher().DownloadAsync();
                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox", $"--proxy-server={ProxyUrl}" }
                });

                using var page = await browser.NewPageAsync();
                _job.Status = "Loading Balbums page...";
                await page.GoToAsync(_url, new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded }
                }).WaitAsync(token);

                var firstDownloadButton = await page.QuerySelectorAsync("a[href*='dl.balbums.st/file/']");
                if (firstDownloadButton == null)
                    throw new InvalidOperationException("Balbums's first download link was not found.");

                var intermediateUrl = await page.EvaluateFunctionAsync<string>("element => element.href", firstDownloadButton);
                if (!Uri.TryCreate(intermediateUrl, UriKind.Absolute, out var intermediateUri) ||
                    !intermediateUri.Host.Equals("dl.balbums.st", StringComparison.OrdinalIgnoreCase) ||
                    !intermediateUri.AbsolutePath.StartsWith("/file/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Balbums returned an unexpected download link.");

                _job.Status = "Opening Balbums download page...";
                var navigation = page.WaitForNavigationAsync(new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded }
                });
                await page.EvaluateFunctionAsync("element => { element.target = '_self'; element.click(); }", firstDownloadButton);
                await navigation.WaitAsync(token);

                var downloadButton = await page.WaitForSelectorAsync("#download-btn", new WaitForSelectorOptions
                {
                    Timeout = 30000
                });
                if (downloadButton == null)
                    throw new InvalidOperationException("Balbums's final download button was not found.");

                var downloadResponse = new TaskCompletionSource<(string Url, string FileName, string ContentType)>(TaskCreationOptions.RunContinuationsAsynchronously);
                page.Response += (_, args) =>
                {
                    var response = args.Response;
                    var disposition = GetHeader(response.Headers, "content-disposition");
                    var contentType = GetHeader(response.Headers, "content-type");
                    if (disposition.Contains("attachment", StringComparison.OrdinalIgnoreCase) ||
                        contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                        contentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
                        contentType.StartsWith("application/force-download", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadResponse.TrySetResult((response.Url, GetDispositionFileName(disposition), contentType));
                    }
                };

                _job.Status = "Clicking Balbums download button...";
                await downloadButton.ClickAsync();
                var fileResponse = await downloadResponse.Task.WaitAsync(TimeSpan.FromSeconds(60), token);

                var name = fileResponse.FileName;
                var extension = Path.GetExtension(name);
                if (string.IsNullOrWhiteSpace(name))
                    name = await page.EvaluateFunctionAsync<string>("() => document.querySelector('h1')?.innerText || document.title || ''");
                if (string.IsNullOrWhiteSpace(extension))
                    extension = GetExtension(fileResponse.Url, fileResponse.ContentType);
                name = Path.GetFileNameWithoutExtension(name);
                name = SharedScraperLogic.SanitizeFileName(name, _downloadPath);

                var fullPath = Path.Combine(_downloadPath, $"{name}{extension}");
                _job.Filename = name;
                _job.FinalFilePath = fullPath;
                _job.Status = "Downloading from Balbums...";

                await SharedScraperLogic.DownloadWithProgressAsync(fileResponse.Url, fullPath, page.Url, name, 1, _job, token);
            }
            finally
            {
                if (browser != null && !browser.IsClosed)
                    await browser.CloseAsync();
            }
        }

        private static bool IsBalbumsHost(string host) =>
            host.Equals("balbums.st", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".balbums.st", StringComparison.OrdinalIgnoreCase);

        private static string GetHeader(IReadOnlyDictionary<string, string> headers, string name) =>
            headers.FirstOrDefault(header => header.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? string.Empty;

        private static string GetDispositionFileName(string disposition)
        {
            if (string.IsNullOrWhiteSpace(disposition)) return string.Empty;

            try
            {
                var parsed = ContentDispositionHeaderValue.Parse(disposition);
                var fileName = parsed.FileNameStar ?? parsed.FileName;
                return string.IsNullOrWhiteSpace(fileName)
                    ? string.Empty
                    : Path.GetFileName(fileName.Trim('"'));
            }
            catch (FormatException)
            {
                return string.Empty;
            }
        }

        private static string GetExtension(string url, string contentType)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                var extension = Path.GetExtension(uri.AbsolutePath);
                if (!string.IsNullOrWhiteSpace(extension)) return extension;
            }

            return contentType.ToLowerInvariant() switch
            {
                "video/webm" => ".webm",
                "video/quicktime" => ".mov",
                "video/x-matroska" => ".mkv",
                _ => ".mp4"
            };
        }
    }
}
