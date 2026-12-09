using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using System.Text.RegularExpressions;

namespace Siphon.Services.LegacyDownloaders.Video
{
    public class Rule34VideoDownloader
    {
        private const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        // Max characters of page HTML written to the log on failure
        private const int MaxHtmlLogLength = 20000;

        private string _path, _url;
        private DownloadJob _job;
        private readonly ILogger _logger;
        private readonly Dictionary<string, string> _cookies;
        private readonly TorProxyManager _proxyManager;

        public Rule34VideoDownloader(string p, string u, DownloadJob job, ILogger logger, Dictionary<string, string> cookies = null, TorProxyManager proxyManager = null)
        {
            _path = p;
            _url = u;
            _job = job;
            _logger = logger;
            _cookies = cookies ?? new Dictionary<string, string>();
            _proxyManager = proxyManager;
        }

        private sealed class DownloadOption
        {
            public string Text { get; set; }
            public string Href { get; set; }
        }

        /// <summary>Throws if the site answered with a plain "Access denied" page (UA/IP block).</summary>
        private async Task ThrowIfAccessDeniedAsync(IPage page, int attempt)
        {
            var bodyText = await page.EvaluateFunctionAsync<string>("() => (document.body?.innerText || '').trim()");
            if (bodyText != null && bodyText.StartsWith("Access denied", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError($"Attempt {attempt}: Site returned 'Access denied'.");
                throw new InvalidOperationException("Site returned 'Access denied' (IP/UA blocked, not a Turnstile challenge).");
            }
        }

        /// <summary>Throws if a Cloudflare Turnstile / challenge page is showing.</summary>
        private async Task ThrowIfTurnstileAsync(IPage page, int attempt, DownloadJob job)
        {
            bool blocked = await page.EvaluateFunctionAsync<bool>(@"() => {
    const title = (document.title || '').toLowerCase();
    return title.includes('just a moment')
        || title.includes('attention required')
        || !!document.querySelector(
            'iframe[src*=""challenges.cloudflare.com""], ' +
            '.cf-turnstile, ' +
            'input[name=""cf-turnstile-response""], ' +
            '#challenge-form, #cf-challenge-running, #challenge-stage');
}");

            if (blocked)
            {
                _logger.LogError($"Attempt {attempt}: Cloudflare Turnstile challenge detected.");
                job.Status = "Blocked by Cloudflare Turnstile challenge. Please solve it manually in a browser.";
                throw new InvalidOperationException("Cloudflare Turnstile challenge detected. Cannot continue without solving it.");
            }
        }

        /// <summary>Writes the current page URL and HTML to the log (truncated) for debugging a failure.</summary>
        private async Task LogHtmlAsync(IPage page, int attempt, string reason)
        {
            try
            {
                if (page == null || page.IsClosed) return;

                var html = await page.EvaluateFunctionAsync<string>(@"() => {
    const c = document.body.cloneNode(true);
    c.querySelectorAll('script,style,template,svg,noscript').forEach(e => e.remove());
    return c.outerHTML;
}");

                _logger.LogError($"Attempt {attempt}: Page HTML at failure ({reason}). URL: {page.Url}{Environment.NewLine}{html}");
            }
            catch (Exception dumpEx)
            {
                // Never let the logging hide the real error
                _logger.LogWarning(dumpEx, $"Attempt {attempt}: Failed to read page HTML for logging");
            }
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
                    _job.Status = $"Initializing Rule34Video Scraper (Try {attempt})...";
                    _logger.LogInformation($"Attempt {attempt}: Initializing Rule34Video Scraper for {_url}");

                    await new BrowserFetcher().DownloadAsync();

                    var launchOptions = new LaunchOptions
                    {
                        Headless = true,
                        Args = new[] { "--no-sandbox" }
                    };

                    // Add Tor proxy if available
                    if (_proxyManager != null)
                    {
                        launchOptions.Args = launchOptions.Args.Concat(new[] { "--proxy-server=socks5://127.0.0.1:9050" }).ToArray();
                    }

                    IPage page = null;

                    try
                    {
                        browser = await Puppeteer.LaunchAsync(launchOptions);
                        page = await browser.NewPageAsync();

                        // The site returns 403 "Access denied" for the default HeadlessChrome user agent
                        await page.SetUserAgentAsync(UserAgent);
                        await page.SetExtraHttpHeadersAsync(new Dictionary<string, string>
                        {
                            ["Accept-Language"] = "en-US,en;q=0.9"
                        });

                        // Set cookies if provided
                        if (_cookies != null && _cookies.Count > 0)
                        {
                            _job.Status = "Setting cookies...";
                            var cookieParams = new List<CookieParam>();
                            foreach (var cookie in _cookies)
                            {
                                cookieParams.Add(new CookieParam { Name = cookie.Key, Value = cookie.Value, Domain = "rule34video.com", Path = "/" });
                            }
                            await page.SetCookieAsync(cookieParams.ToArray());
                            _logger.LogInformation($"Attempt {attempt}: Set {_cookies.Count} cookies for rule34video.com");
                        }

                        _job.Status = "Navigating to Video Page...";
                        _logger.LogInformation($"Attempt {attempt}: Navigating to {_url}");
                        await page.GoToAsync(_url, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded } }).WaitAsync(token);

                        // Fail fast on a block page or a Cloudflare challenge
                        await ThrowIfAccessDeniedAsync(page, attempt);
                        await ThrowIfTurnstileAsync(page, attempt, _job);

                        // Extract Title for Filename
                        try
                        {
                            await page.WaitForSelectorAsync("h1.title_video", new WaitForSelectorOptions { Timeout = 5000 }).WaitAsync(token);
                            var h1 = await page.QuerySelectorAsync("h1.title_video");
                            name = SharedScraperLogic.SanitizeFileName(SharedScraperLogic.CleanTitle(await page.EvaluateFunctionAsync<string>("e => e.innerText", h1)), _path);
                            _logger.LogInformation($"Attempt {attempt}: Extracted video title '{name}'");
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // The title may be missing because a challenge is blocking the page, so check again
                            await ThrowIfAccessDeniedAsync(page, attempt);
                            await ThrowIfTurnstileAsync(page, attempt, _job);

                            name = "R34Video_" + DateTime.Now.Ticks;
                            _logger.LogWarning(ex, $"Attempt {attempt}: Failed to extract title. Defaulting to '{name}'");
                        }

                        _job.Status = "Finding highest resolution...";

                        // Wait for the button, then click until the sheet opens (the page JS may not have bound yet)
                        const string downloadBtn = "button.js-vp-sheet[data-sheet='download']";
                        const string openSheet = ".vp-sheet.is-open[data-sheet='download']";

                        await page.WaitForSelectorAsync(downloadBtn, new WaitForSelectorOptions { Timeout = 10000 }).WaitAsync(token);

                        bool opened = false;
                        for (int click = 1; click <= 3 && !opened; click++)
                        {
                            await page.ClickAsync(downloadBtn);
                            try
                            {
                                await page.WaitForSelectorAsync(openSheet, new WaitForSelectorOptions { Timeout = 3000 }).WaitAsync(token);
                                opened = true;
                            }
                            catch (WaitTaskTimeoutException)
                            {
                                _logger.LogWarning($"Attempt {attempt}: Download sheet did not open after click {click}");
                                await ThrowIfTurnstileAsync(page, attempt, _job);
                            }
                        }

                        if (!opened) throw new Exception("Download sheet did not open after 3 clicks.");

                        // Read every link in the sheet: text (e.g. "MP4 1080p 25 MB") and href
                        var options = await page.EvaluateFunctionAsync<DownloadOption[]>(@"() =>
    Array.from(document.querySelectorAll('.vp-sheet.is-open[data-sheet=""download""] a.vp-sheet__item'))
         .map(a => ({ text: a.innerText, href: a.href }))");

                        if (options == null || options.Length == 0) throw new Exception("No download links found on page.");

                        _logger.LogInformation($"Attempt {attempt}: Found options: {string.Join(" | ", options.Select(o => o.Text?.Replace("\n", " ")))}");

                        string bestUrl = null;
                        int maxRes = 0;

                        foreach (var opt in options)
                        {
                            // Match digits followed by 'p' (e.g., 720p, 1080p)
                            var m = Regex.Match(opt.Text ?? "", @"(\d+)p");
                            if (m.Success && int.TryParse(m.Groups[1].Value, out int r) && r > maxRes && !string.IsNullOrWhiteSpace(opt.Href))
                            {
                                maxRes = r;
                                bestUrl = opt.Href;
                            }
                        }

                        if (string.IsNullOrEmpty(bestUrl)) throw new Exception("Could not determine best resolution link.");

                        _job.Status = $"Selected {maxRes}p. Starting download...";
                        _logger.LogInformation($"Attempt {attempt}: Selected {maxRes}p resolution. Target URL: {bestUrl}");

                        // Capture the session cookies the download link is bound to
                        var browserCookies = await page.GetCookiesAsync(bestUrl);
                        var cookieHeader = string.Join("; ", browserCookies.Select(c => $"{c.Name}={c.Value}"));
                        _logger.LogInformation($"Attempt {attempt}: Captured cookies for download: {string.Join(", ", browserCookies.Select(c => c.Name))}");

                        await browser.CloseAsync();
                        browser = null;

                        token.ThrowIfCancellationRequested();

                        fullPath = Path.Combine(_path, $"{name}.mp4");
                        _job.FinalFilePath = fullPath;
                        _job.Filename = name;   // DownloadManager archives and cleans up by Filename

                        // Same UA, cookies and proxy choice as the browser so the session-bound token is accepted
                        await SharedScraperLogic.DownloadWithProgressAsync(
                            bestUrl, fullPath, _url, name, attempt, _job, token,
                            cookieHeader: cookieHeader,
                            userAgent: UserAgent,
                            useProxy: _proxyManager != null);

                        _logger.LogInformation($"Attempt {attempt}: Download completed successfully for {_url}");

                        return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Log the page HTML while the browser is still open, then let the outer handlers retry
                        await LogHtmlAsync(page, attempt, ex.GetType().Name);
                        throw;
                    }
                }
                catch (OperationCanceledException)
                {
                    _logger.LogWarning($"Download canceled for {_url}");
                    if (browser != null && !browser.IsClosed) await browser.CloseAsync();
                    if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath)) try { File.Delete(fullPath); } catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Attempt {attempt}: Error scraping/downloading {_url}");
                    if (browser != null && !browser.IsClosed) await browser.CloseAsync();
                    if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath)) try { File.Delete(fullPath); } catch { }

                    if (attempt == maxRetries)
                    {
                        _logger.LogError($"Max retries reached for {_url}. Failing job.");
                        throw;
                    }
                    _job.Status = $"R34Video Error: {ex.Message}. Retrying...";
                    await Task.Delay(2000, token);
                }
            }
        }
    }
}