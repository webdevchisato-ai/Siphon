// Services/LookupServices/LeakedZoneAPI.cs
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Siphon.Services.LookupServices
{
    // LeakedZone has no JSON API: every listing is a server-rendered HTML page.
    //
    //   /creators?sort=views&page=N          30 creators a page (avatar, name, @username, total views)
    //   /{username}                          creator profile (404 when the creator doesn't exist)
    //   /{username}/video?page=N[&sort=]     48 videos a page, sort = views | longest
    //   /{username}/short?page=N             shorts (vertical clips) for that creator
    //   /videos?page=N[&sort=most_viewed]    site-wide newest videos, 24 a page
    //
    // Every video card already carries its thumbnail and its duration, so no ffprobe / preview
    // work is needed here. A page past the end comes back 200 with no cards. The page selector's
    // "data-last" attribute gives the real page count.
    //
    // /search sits behind a Cloudflare challenge, so creator search is done by opening the
    // creator's profile directly (exact username) instead.
    //
    // The site is fronted by Cloudflare, so pages are fetched from inside a real (headless)
    // browser, through the main VPN relay – the same way LeakedzoneDownloader loads video pages.
    public class LeakedZoneAPI
    {
        private readonly ILogger<LeakedZoneAPI> _logger;
        public const string Domain = "leakedzone.com";
        private const string BaseUrl = "https://leakedzone.com";
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        // Whatever VPN or Tor is selected in the UI (the same connection LeakedzoneDownloader uses)
        private const string Proxy = Siphon.Services.Vpn.VpnService.MainProxy;

        // The caller advances Offset in steps of 50, so one Siphon "page" == one LeakedZone page.
        private const int PageSize = 50;

        // Service values used by the Service dropdown for this site
        public const string ServiceVideos = "video";
        public const string ServiceVideosMostViewed = "video-views";
        public const string ServiceVideosLongest = "video-longest";
        public const string ServiceShorts = "short";

        private const string FetchScript = @"async (u) => {
            const r = await fetch(u, { credentials: 'include' });
            return { status: r.status, body: await r.text() };
        }";

        private static readonly Regex VideoHref = new(@"^https?://(?:www\.)?leakedzone\.com/(?<user>[^/?#]+)/(?<kind>video|short)/(?<id>\d+)/?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CreatorHref = new(@"^https?://(?:www\.)?leakedzone\.com/(?<user>[^/?#]+)/?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex Duration = new(@"^\s*(?:(?<h>\d+):)?(?<m>\d{1,2}):(?<s>\d{2})\s*$", RegexOptions.Compiled);
        private static readonly Regex Ago = new(@"(?<n>\d+)\s+(?<unit>second|minute|hour|day|week|month|year)s?\s+ago", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex Views = new(@"(?<n>[\d.,]+)\s*(?<mult>[KMB])?\s*views", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Top-level paths that are site pages, not creators
        private static readonly HashSet<string> ReservedPaths = new(StringComparer.OrdinalIgnoreCase)
        {
            "creators", "videos", "shorts", "feed", "search", "premium", "login", "register", "user",
            "support", "request-model", "usc2257", "privacy-policy", "offer-terms", "return-and-refund-policy",
            "v2", "storage", "m3u8"
        };

        /// <summary>
        /// Total page count for the lookup that just ran, or -1 when unknown.
        /// Read by ExternalIntegrationsModel to build the page selector.
        /// </summary>
        public int LastKnownPageCount { get; private set; } = -1;

        /// <summary>
        /// True when LastKnownPageCount came from the site's own page selector.
        /// </summary>
        public bool LastPageCountIsExact { get; private set; } = false;

        public LeakedZoneAPI(ILogger<LeakedZoneAPI> logger)
        {
            _logger = logger;
        }

        public class PostResult
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public string User { get; set; }
            public string Service { get; set; }
            public string ThumbnailUrl { get; set; }
            public string FirstVideoUrl { get; set; }
            public string OriginalUrl { get; set; }
            public int AttachmentCount { get; set; }
            public bool HasVideo { get; set; }
            public DateTime Published { get; set; }
            public double VideoDuration { get; set; }
        }

        public class CreatorResult
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Service { get; set; }
            public string ProfileIconUrl { get; set; }
            public DateTime Updated { get; set; }
            public DateTime Indexed { get; set; }
            public int Favorited { get; set; }
        }

        public class CreatorCrawlResult
        {
            public List<CreatorResult> Creators { get; set; } = new();
            public string NextUrl { get; set; }
            public int PagesCrawled { get; set; }
        }

        /// <summary>True for any leakedzone.com address (pages, CDN images, playlists).</summary>
        public static bool IsLeakedZoneUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            return uri.Host.Equals(Domain, StringComparison.OrdinalIgnoreCase) ||
                   uri.Host.EndsWith("." + Domain, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Turns whatever the user typed (a username, "@username", or any leakedzone.com URL
        /// for that creator) into the bare username. Returns null when nothing usable is left.
        /// </summary>
        public static string NormalizeUsername(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            string s = input.Trim();

            if (s.StartsWith("http", StringComparison.OrdinalIgnoreCase) || s.Contains("leakedzone.com", StringComparison.OrdinalIgnoreCase))
            {
                if (!s.StartsWith("http", StringComparison.OrdinalIgnoreCase)) s = "https://" + s;
                if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
                var first = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                s = first ?? "";
            }

            s = s.TrimStart('@').Trim().Trim('/');
            s = WebUtility.UrlDecode(s);

            if (string.IsNullOrWhiteSpace(s) || ReservedPaths.Contains(s)) return null;
            if (s.Contains('/') || s.Contains('?') || s.Contains('#')) return null;
            return s;
        }

        // ---------------------------------------------------------------- posts

        public async Task<List<PostResult>> FetchPostsAsync(string serviceType, string searchUser, int offset)
        {
            int pageNumber = (Math.Max(0, offset) / PageSize) + 1;
            string username = NormalizeUsername(searchUser);

            if (!string.IsNullOrWhiteSpace(searchUser) && username == null)
            {
                return new List<PostResult> { new PostResult { Id = "Not Found" } };
            }

            string url = BuildPostsUrl(serviceType, username, pageNumber);
            _logger.LogInformation($"Fetching LeakedZone page: {url}");

            try
            {
                return await WithBrowserAsync(async fetch =>
                {
                    var (status, html) = await fetch(url);

                    if (status == 404)
                    {
                        return new List<PostResult> { new PostResult { Id = "Not Found" } };
                    }

                    if (IsChallenge(status, html))
                    {
                        return new List<PostResult> { new PostResult { Id = "LeakedZone Error: Cloudflare blocked the lookup. Try rotating or switching the main VPN connection." } };
                    }

                    if (status < 200 || status >= 300)
                    {
                        _logger.LogError($"LeakedZone page failed: HTTP {status} for {url}");
                        return new List<PostResult> { new PostResult { Id = $"LeakedZone Error: the site answered HTTP {status}." } };
                    }

                    var doc = new HtmlDocument();
                    doc.LoadHtml(html);

                    var posts = ParseVideoCards(doc, username);
                    UpdatePageCount(doc, pageNumber, posts.Count);

                    if (posts.Count == 0)
                    {
                        // Past the last page (or a creator with nothing in this tab)
                        return new List<PostResult> { new PostResult { Id = "End Of Posts" } };
                    }

                    return posts;
                });
            }
            catch (Exception ex)
            {
                _logger.LogError($"LeakedZone Fetch Error: {ex.Message}");
                return new List<PostResult> { new PostResult { Id = "LeakedZone Error: could not reach leakedzone.com (" + ex.Message + ")" } };
            }
        }

        private static string BuildPostsUrl(string serviceType, string username, int pageNumber)
        {
            string service = string.IsNullOrWhiteSpace(serviceType) ? "all" : serviceType.ToLowerInvariant();
            var query = new List<string>();

            string path;
            if (username == null)
            {
                // Site-wide feed. Shorts have no paged site-wide listing, so they fall back to videos.
                path = "/videos";
                if (service == ServiceVideosMostViewed) query.Add("sort=most_viewed");
            }
            else if (service == ServiceShorts)
            {
                path = $"/{Uri.EscapeDataString(username)}/short";
            }
            else
            {
                path = $"/{Uri.EscapeDataString(username)}/video";
                if (service == ServiceVideosMostViewed) query.Add("sort=views");
                else if (service == ServiceVideosLongest) query.Add("sort=longest");
            }

            if (pageNumber > 1) query.Add($"page={pageNumber}");
            return BaseUrl + path + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        }

        private List<PostResult> ParseVideoCards(HtmlDocument doc, string username)
        {
            // On a creator page the cards sit in #media-items-videos / #media-items-shorts. Restricting to
            // that grid keeps "recommended" cards from other creators out. The site-wide feed has no such grid.
            var grid = doc.DocumentNode.SelectSingleNode("//*[starts-with(@id,'media-items-')]");
            var scope = grid ?? doc.DocumentNode;

            var anchors = scope.SelectNodes(".//a[@href]") ?? Enumerable.Empty<HtmlNode>();
            var seen = new HashSet<string>();
            var results = new List<PostResult>();

            foreach (var a in anchors)
            {
                string href = WebUtility.HtmlDecode(a.GetAttributeValue("href", ""));
                var m = VideoHref.Match(href);
                if (!m.Success) continue;

                var img = a.SelectSingleNode(".//img");
                if (img == null) continue;

                string user = m.Groups["user"].Value;
                string kind = m.Groups["kind"].Value.ToLowerInvariant();
                string id = m.Groups["id"].Value;

                if (username != null && !user.Equals(username, StringComparison.OrdinalIgnoreCase)) continue;
                if (!seen.Add(kind + id)) continue;

                string thumb = img.GetAttributeValue("src", null) ?? img.GetAttributeValue("data-src", null);
                if (!string.IsNullOrWhiteSpace(thumb)) thumb = WebUtility.HtmlDecode(thumb);

                string alt = WebUtility.HtmlDecode(img.GetAttributeValue("alt", "")).Trim();

                double seconds = 0;
                foreach (var span in a.SelectNodes(".//span") ?? Enumerable.Empty<HtmlNode>())
                {
                    seconds = ParseDuration(span.InnerText);
                    if (seconds > 0) break;
                }

                DateTime published = DateTime.Now;
                foreach (var div in a.SelectNodes(".//div[not(*)]") ?? Enumerable.Empty<HtmlNode>())
                {
                    string text = WebUtility.HtmlDecode(div.InnerText);
                    if (text.Contains(" ago", StringComparison.OrdinalIgnoreCase))
                    {
                        published = ParseRelative(text);
                        break;
                    }
                }

                string pageUrl = $"{BaseUrl}/{user}/{kind}/{id}";

                results.Add(new PostResult
                {
                    Id = id,
                    Title = string.IsNullOrWhiteSpace(alt) ? $"{user} {kind} #{id}" : alt,
                    User = user,
                    Service = kind == "short" ? "LeakedZone Short" : "LeakedZone Video",
                    ThumbnailUrl = thumb,
                    // There is no direct file: the stream address is scrambled into the page and signed.
                    // The page address is what the downloader takes, and it marks the post as LeakedZone.
                    FirstVideoUrl = pageUrl,
                    OriginalUrl = pageUrl,
                    AttachmentCount = 1,
                    HasVideo = true,
                    Published = published,
                    VideoDuration = seconds
                });
            }

            return results;
        }

        private void UpdatePageCount(HtmlDocument doc, int pageNumber, int returnedCount)
        {
            var jump = doc.DocumentNode.SelectSingleNode("//*[contains(concat(' ', normalize-space(@class), ' '), ' page-jump-btn ')][@data-last]");
            if (jump != null && int.TryParse(jump.GetAttributeValue("data-last", ""), out int last) && last > 0)
            {
                LastKnownPageCount = last;
                LastPageCountIsExact = true;
                return;
            }

            // No page selector: a single page of results (or we're past the end)
            if (returnedCount > 0)
            {
                LastKnownPageCount = pageNumber;
                LastPageCountIsExact = pageNumber == 1;
            }
        }

        // ---------------------------------------------------------------- creators

        /// <summary>
        /// Crawls the creator listing (most viewed first), up to maxPages pages, starting at
        /// startUrl (or page 1). NextUrl is where to carry on later, null once the listing ends.
        /// </summary>
        public async Task<CreatorCrawlResult> CrawlCreatorsAsync(string startUrl = null, int maxPages = 10)
        {
            var result = new CreatorCrawlResult();
            string currentUrl = string.IsNullOrWhiteSpace(startUrl) ? $"{BaseUrl}/creators?sort=views" : startUrl;

            try
            {
                await WithBrowserAsync(async fetch =>
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    while (currentUrl != null && result.PagesCrawled < maxPages)
                    {
                        var (status, html) = await fetch(currentUrl);

                        if (IsChallenge(status, html) || status < 200 || status >= 300)
                        {
                            _logger.LogWarning($"LeakedZone creator crawl stopped at {currentUrl}: HTTP {status}");
                            result.NextUrl = currentUrl; // try this page again next time
                            return 0;
                        }

                        var doc = new HtmlDocument();
                        doc.LoadHtml(html);

                        var pageCreators = ParseCreatorCards(doc);
                        result.PagesCrawled++;

                        foreach (var c in pageCreators)
                        {
                            if (seen.Add(c.Id)) result.Creators.Add(c);
                        }

                        int current = GetPageNumber(currentUrl);
                        var jump = doc.DocumentNode.SelectSingleNode("//*[contains(concat(' ', normalize-space(@class), ' '), ' page-jump-btn ')][@data-last]");
                        int last = jump != null && int.TryParse(jump.GetAttributeValue("data-last", ""), out int l) ? l : current;

                        currentUrl = (pageCreators.Count == 0 || current >= last) ? null : SetPageNumber(currentUrl, current + 1);
                        result.NextUrl = currentUrl;

                        if (result.PagesCrawled <= 2 || result.PagesCrawled % 10 == 0)
                        {
                            _logger.LogInformation($"[LeakedZone] Creator page {current}/{last}: {pageCreators.Count} creators (total {result.Creators.Count}).");
                        }
                    }

                    return 0;
                });
            }
            catch (Exception ex)
            {
                _logger.LogError($"LeakedZone Creators Fetch Error: {ex.Message}");
                if (result.NextUrl == null && result.PagesCrawled == 0) result.NextUrl = currentUrl;
            }

            return result;
        }

        /// <summary>
        /// /search is behind a Cloudflare challenge, so "search" opens the creator's profile
        /// directly. Returns that one creator, or an empty list when the username doesn't exist.
        /// </summary>
        public async Task<List<CreatorResult>> SearchCreatorsAsync(string query)
        {
            var candidates = new List<string>();
            string normalized = NormalizeUsername(query);
            if (normalized != null) candidates.Add(normalized);

            // "Belle Delphine" -> "belledelphine"
            string squashed = normalized?.Replace(" ", "");
            if (!string.IsNullOrWhiteSpace(squashed) && !candidates.Contains(squashed, StringComparer.OrdinalIgnoreCase)) candidates.Add(squashed);

            candidates = candidates.Where(c => !c.Contains(' ')).ToList();
            if (candidates.Count == 0) return new List<CreatorResult>();

            try
            {
                return await WithBrowserAsync(async fetch =>
                {
                    foreach (var username in candidates)
                    {
                        var (status, html) = await fetch($"{BaseUrl}/{Uri.EscapeDataString(username)}");
                        if (status != 200 || IsChallenge(status, html)) continue;

                        var doc = new HtmlDocument();
                        doc.LoadHtml(html);

                        string name = WebUtility.HtmlDecode(doc.DocumentNode.SelectSingleNode("//main//h1")?.InnerText ?? doc.DocumentNode.SelectSingleNode("//h1")?.InnerText ?? "").Trim();
                        string icon = Meta(doc, "og:image");
                        string description = Meta(doc, "og:description") ?? "";

                        // A profile page always has the Videos / Shorts / Photos tabs
                        if (doc.DocumentNode.SelectSingleNode("//*[@id='mediaTabBar']") == null && string.IsNullOrWhiteSpace(name)) continue;

                        return new List<CreatorResult>
                        {
                            new CreatorResult
                            {
                                Id = username,
                                Name = string.IsNullOrWhiteSpace(name) ? username : name,
                                Service = ServiceVideos,
                                ProfileIconUrl = icon,
                                Updated = DateTime.MinValue,
                                Indexed = DateTime.MinValue,
                                Favorited = ParseViews(description)
                            }
                        };
                    }

                    return new List<CreatorResult>();
                });
            }
            catch (Exception ex)
            {
                _logger.LogError($"LeakedZone creator search error: {ex.Message}");
                return new List<CreatorResult>();
            }
        }

        private List<CreatorResult> ParseCreatorCards(HtmlDocument doc)
        {
            var results = new List<CreatorResult>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var a in doc.DocumentNode.SelectNodes("//a[@href]") ?? Enumerable.Empty<HtmlNode>())
            {
                // Creator cards are the only links with a square avatar plus an "@username" line
                string cls = a.GetAttributeValue("class", "");
                if (!cls.Contains("group")) continue;

                string href = WebUtility.HtmlDecode(a.GetAttributeValue("href", ""));
                var m = CreatorHref.Match(href);
                if (!m.Success) continue;

                string username = m.Groups["user"].Value;
                if (ReservedPaths.Contains(username) || !seen.Add(username)) continue;

                var img = a.SelectSingleNode(".//img");
                if (img == null) continue;

                string name = WebUtility.HtmlDecode(img.GetAttributeValue("alt", "")).Trim();
                int views = 0;

                foreach (var div in a.SelectNodes(".//div[not(*)]") ?? Enumerable.Empty<HtmlNode>())
                {
                    string text = WebUtility.HtmlDecode(div.InnerText).Trim();
                    if (text.EndsWith("views", StringComparison.OrdinalIgnoreCase)) views = ParseViews(text);
                    else if (string.IsNullOrWhiteSpace(name) && !text.StartsWith("@")) name = text;
                }

                string icon = img.GetAttributeValue("src", null) ?? img.GetAttributeValue("data-src", null);

                results.Add(new CreatorResult
                {
                    Id = username,
                    Name = string.IsNullOrWhiteSpace(name) ? username : name,
                    // "video" is the tab "Show Posts" opens for this creator
                    Service = ServiceVideos,
                    ProfileIconUrl = string.IsNullOrWhiteSpace(icon) ? null : WebUtility.HtmlDecode(icon),
                    Updated = DateTime.MinValue,
                    Indexed = DateTime.MinValue,
                    Favorited = views
                });
            }

            return results;
        }

        // ---------------------------------------------------------------- browser

        /// <summary>
        /// Starts a headless browser on leakedzone.com (through the main relay) and hands the
        /// caller a fetch function that runs inside that page, so Cloudflare sees a real browser.
        /// </summary>
        private async Task<T> WithBrowserAsync<T>(Func<Func<string, Task<(int status, string html)>>, Task<T>> work)
        {
            IBrowser browser = null;
            try
            {
                await new BrowserFetcher().DownloadAsync();

                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox", $"--proxy-server={Proxy}" }
                });

                await using var page = await browser.NewPageAsync();
                await page.SetUserAgentAsync(UserAgent);

                // Images, fonts and adverts are never needed for reading the listing
                await page.SetRequestInterceptionAsync(true);
                page.Request += async (_, e) =>
                {
                    try
                    {
                        var type = e.Request.ResourceType;
                        bool sameSite = Uri.TryCreate(e.Request.Url, UriKind.Absolute, out var u) &&
                                        (u.Host.Equals(Domain, StringComparison.OrdinalIgnoreCase));

                        if (type == ResourceType.Image || type == ResourceType.Font || type == ResourceType.Media ||
                            (type == ResourceType.Script && !sameSite && !IsCloudflare(e.Request.Url)))
                        {
                            await e.Request.AbortAsync();
                        }
                        else
                        {
                            await e.Request.ContinueAsync();
                        }
                    }
                    catch { /* request already handled */ }
                };

                try
                {
                    await page.GoToAsync(BaseUrl + "/creators", new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 45000
                    });
                }
                catch (NavigationException) { /* keep going with whatever loaded */ }

                async Task<(int status, string html)> Fetch(string url)
                {
                    var res = await page.EvaluateFunctionAsync<FetchResult>(FetchScript, url);
                    return (res?.Status ?? 0, res?.Body ?? "");
                }

                return await work(Fetch);
            }
            finally
            {
                if (browser != null)
                {
                    try { await browser.CloseAsync(); } catch { }
                }
            }
        }

        private class FetchResult
        {
            public int Status { get; set; }
            public string Body { get; set; }
        }

        private static bool IsCloudflare(string url) =>
            url.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("/cdn-cgi/", StringComparison.OrdinalIgnoreCase);

        private static bool IsChallenge(int status, string html) =>
            (status == 403 || status == 503) &&
            html != null &&
            (html.Contains("Just a moment", StringComparison.OrdinalIgnoreCase) || html.Contains("cf-chl", StringComparison.OrdinalIgnoreCase) || html.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase));

        // ---------------------------------------------------------------- helpers

        private static string Meta(HtmlDocument doc, string property)
        {
            var node = doc.DocumentNode.SelectSingleNode($"//meta[@property='{property}']");
            string value = node?.GetAttributeValue("content", null);
            return string.IsNullOrWhiteSpace(value) ? null : WebUtility.HtmlDecode(value);
        }

        private static double ParseDuration(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            var m = Duration.Match(WebUtility.HtmlDecode(text));
            if (!m.Success) return 0;

            int h = m.Groups["h"].Success ? int.Parse(m.Groups["h"].Value) : 0;
            int min = int.Parse(m.Groups["m"].Value);
            int s = int.Parse(m.Groups["s"].Value);
            return h * 3600 + min * 60 + s;
        }

        /// <summary>"1.8K views · 1 year ago" -> roughly one year before now.</summary>
        private static DateTime ParseRelative(string text)
        {
            var m = Ago.Match(text ?? "");
            if (!m.Success) return DateTime.Now;

            int n = int.Parse(m.Groups["n"].Value);
            return m.Groups["unit"].Value.ToLowerInvariant() switch
            {
                "second" => DateTime.Now.AddSeconds(-n),
                "minute" => DateTime.Now.AddMinutes(-n),
                "hour" => DateTime.Now.AddHours(-n),
                "day" => DateTime.Now.AddDays(-n),
                "week" => DateTime.Now.AddDays(-7 * n),
                "month" => DateTime.Now.AddMonths(-n),
                "year" => DateTime.Now.AddYears(-n),
                _ => DateTime.Now
            };
        }

        /// <summary>"4.4M views" -> 4400000 (capped to int).</summary>
        private static int ParseViews(string text)
        {
            var m = Views.Match(text ?? "");
            if (!m.Success) return 0;

            if (!double.TryParse(m.Groups["n"].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) return 0;

            n *= m.Groups["mult"].Value.ToUpperInvariant() switch
            {
                "K" => 1_000,
                "M" => 1_000_000,
                "B" => 1_000_000_000,
                _ => 1
            };

            return n >= int.MaxValue ? int.MaxValue : (int)Math.Round(n);
        }

        private static int GetPageNumber(string url)
        {
            var m = Regex.Match(url, @"[?&]page=(\d+)");
            return m.Success ? int.Parse(m.Groups[1].Value) : 1;
        }

        private static string SetPageNumber(string url, int page)
        {
            if (Regex.IsMatch(url, @"[?&]page=\d+")) return Regex.Replace(url, @"([?&]page=)\d+", "${1}" + page);
            return url + (url.Contains('?') ? "&" : "?") + "page=" + page;
        }
    }
}
