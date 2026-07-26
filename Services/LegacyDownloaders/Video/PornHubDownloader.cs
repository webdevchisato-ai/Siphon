using PuppeteerSharp;

namespace Siphon.Services.LegacyDownloaders.Video
{
    public class PornHubDownloader
    {
        private string _path, _downloaderSite, _url;
        private DownloadJob _job;

        private sealed class VideoCandidate
        {
            public string Href { get; set; }
            public string Text { get; set; }
            public int Quality { get; set; }
        }

        public PornHubDownloader(string p, string s, string u, DownloadJob job)
        {
            _path = p; _downloaderSite = s; _url = u; _job = job;
        }

        public async Task Download(CancellationToken token)
        {
            int maxRetries = 5;

            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                token.ThrowIfCancellationRequested();

                string name = "Identifying...";
                string fullPath = null;
                IBrowser browser = null;

                try
                {
                    _job.Status = $"Initializing Downix Scraper (Try {attempt})...";
                    await new BrowserFetcher().DownloadAsync();

                    browser = await Puppeteer.LaunchAsync(new LaunchOptions
                    {
                        Headless = true,
                        Args = new[] { "--no-sandbox", "--proxy-server=socks5://127.0.0.1:9050" }
                    });

                    var page = await browser.NewPageAsync();

                    await page.GoToAsync(_downloaderSite, new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded }
                    }).WaitAsync(token);

                    await page.WaitForSelectorAsync("[data-url-input], input[type='url'], input[type='text']")
                        .WaitAsync(token);

                    await page.EvaluateFunctionAsync(@"(url) => {
                        const input = document.querySelector('[data-url-input], input[type=""url""], input[type=""text""]');
                        input.value = url;
                        input.dispatchEvent(new Event('input', { bubbles: true }));
                        input.dispatchEvent(new Event('change', { bubbles: true }));
                    }", _url);

                    await page.WaitForSelectorAsync("[data-start-button]")
                        .WaitAsync(token);

                    _job.Status = "Starting Downix extraction...";
                    await page.ClickAsync("[data-start-button]");

                    _job.Status = "Waiting for Downix download links...";

                    await page.WaitForFunctionAsync(@"() => {
                        const links = document.querySelectorAll('[data-videos] a.video-link[href], .video-list a.video-link[href]');
                        const status = document.querySelector('[data-status]')?.innerText || '';
                        const notice = document.querySelector('[data-notice]')?.innerText || '';
                        const turnstile = document.querySelector('.cf-turnstile, [data-turnstile-widget]');

                        return links.length > 0
                            || /failed|error|unsupported|verification|verify|try again/i.test(status + ' ' + notice)
                            || (turnstile && !document.querySelector('[name=""cf-turnstile-response""]')?.value);
                    }", new WaitForFunctionOptions
                    {
                        Timeout = 90000
                    }).WaitAsync(token);

                    var pageState = await page.EvaluateFunctionAsync<DownixPageState>(@"() => {
                        const links = Array.from(document.querySelectorAll('[data-videos] a.video-link[href], .video-list a.video-link[href]'));

                        return {
                            LinkCount: links.length,
                            Status: document.querySelector('[data-status]')?.innerText || '',
                            Notice: document.querySelector('[data-notice]')?.innerText || '',
                            HasTurnstile: !!document.querySelector('.cf-turnstile, [data-turnstile-widget]'),
                            HasTurnstileToken: !!document.querySelector('[name=""cf-turnstile-response""]')?.value
                        };
                    }");

                    var candidates = await page.EvaluateFunctionAsync<VideoCandidate[]>(@"() => {
                        return Array.from(document.querySelectorAll('[data-videos] a.video-link[href], .video-list a.video-link[href]'))
                            .map(a => {
                                const text = a.innerText || '';
                                const label = a.querySelector('.video-link-label strong')?.innerText || text;
                                const match = label.match(/(\d+)\s*p/i) || text.match(/(\d+)\s*p/i);

                                return {
                                    Href: a.href,
                                    Text: text,
                                    Quality: match ? parseInt(match[1], 10) : 0
                                };
                            })
                            .filter(x => x.Href);
                    }");

                    if (candidates == null || candidates.Length == 0)
                    {
                        if (pageState.HasTurnstile && !pageState.HasTurnstileToken)
                            throw new Exception("Downix is waiting for Cloudflare verification, so no download links were rendered.");

                        throw new Exception($"No Downix download links found. Status: {pageState.Status} Notice: {pageState.Notice}");
                    }

                    var best = candidates
                        .OrderByDescending(x => x.Quality)
                        .First();

                    if (string.IsNullOrWhiteSpace(best.Href))
                        throw new Exception("Best Downix download link had no URL.");

                    var tEl = await page.QuerySelectorAsync("[data-title]");
                    if (tEl != null)
                    {
                        name = SharedScraperLogic.SanitizeFileName(
                            await page.EvaluateFunctionAsync<string>("e => e.innerText", tEl),
                            _path
                        );
                    }

                    _job.Status = best.Quality > 0
                        ? $"Found {best.Quality}p. Downloading..."
                        : "Found best available download. Downloading...";

                    string dlUrl = best.Href;

                    await browser.CloseAsync();
                    browser = null;

                    token.ThrowIfCancellationRequested();

                    fullPath = Path.Combine(_path, $"{name}.mp4");
                    _job.FinalFilePath = fullPath;

                    await SharedScraperLogic.DownloadWithProgressAsync(
                        dlUrl,
                        fullPath,
                        _downloaderSite,
                        name,
                        attempt,
                        _job,
                        token
                    );

                    return;
                }
                catch (OperationCanceledException)
                {
                    if (browser != null && !browser.IsClosed) await browser.CloseAsync();
                    if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath)) try { File.Delete(fullPath); } catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    if (browser != null && !browser.IsClosed) await browser.CloseAsync();
                    if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath)) try { File.Delete(fullPath); } catch { }

                    if (attempt == maxRetries) throw;

                    _job.Status = $"Downix Error: {ex.Message}. Retrying...";
                    await Task.Delay(2000, token);
                }
            }
        }

        private sealed class DownixPageState
        {
            public int LinkCount { get; set; }
            public string Status { get; set; }
            public string Notice { get; set; }
            public bool HasTurnstile { get; set; }
            public bool HasTurnstileToken { get; set; }
        }
    }
}