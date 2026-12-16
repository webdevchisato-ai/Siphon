// Services/LookupServices/NotFansAPI.cs
using HtmlAgilityPack;
using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;

namespace Siphon.Services.LookupServices
{
    /// <summary>
    /// NotFans lookup. NotFans runs on Kernel Video Sharing (KVS): there is no JSON API,
    /// no creators and no posts, just a video search. So this works like Rule34: the
    /// "User ID or Name" box is the search text, and every result is a single video.
    ///
    /// How the site works (checked against the live site, 2026-12-15):
    /// - Search: /search/{q}/ for page 1. Later pages are fetched with KVS's block loader:
    ///   /search/{q}/?mode=async&amp;function=get_block&amp;block_id=list_videos_videos_list_search_result
    ///   &amp;q={q}&amp;category_ids=&amp;sort_by={sort}&amp;from_videos={page}
    ///   24 videos a page. Sort values: "" (most relevant), post_date, video_viewed, rating,
    ///   duration, most_commented, most_favourited.
    /// - No search text: /latest-updates/ and /latest-updates/{page}/.
    /// - Searches are rate limited (HTTP 429 after a few quick searches), so they are spaced
    ///   out and retried. Video pages are not limited the same way.
    /// - Listings only carry id, title and thumbnail. Each video page has the duration
    ///   ("Duration: &lt;em&gt;0:27&lt;/em&gt;"), the upload age ("Submitted: &lt;em&gt;4 weeks ago&lt;/em&gt;")
    ///   and the player's flashvars, whose video_url is a plain /get_file/ link that redirects
    ///   to the CDN and needs no cookies. That link carries an access token, so it is only
    ///   used for previews and durations; downloads use the video page URL.
    /// </summary>
    public class NotFansAPI
    {
        public const string Domain = "notfans.com";
        private const string BaseUrl = "https://notfans.com";
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        // The caller advances Offset in steps of 50, so one Siphon "page" == one NotFans page (24 videos).
        private const int PageSize = 50;

        // Searches get HTTP 429 when sent quickly, so keep at least this long between listing requests
        private static readonly TimeSpan ListingGap = TimeSpan.FromMilliseconds(2500);
        private static readonly SemaphoreSlim _listingGate = new(1, 1);
        private static DateTime _lastListingRequest = DateTime.MinValue;

        // Video pages (for duration and the playable link), a few at a time
        private static readonly SemaphoreSlim _videoPageGate = new(4, 4);

        // Durations and upload ages don't change, so remember them per video id
        private static readonly ConcurrentDictionary<string, (double Duration, DateTime Published)> _videoInfoCache = new();

        // Total pages per query + sort. Stays the same while the user pages through it.
        private static readonly ConcurrentDictionary<string, int> _pageCountCache = new(StringComparer.OrdinalIgnoreCase);

        private static readonly HttpClient _client = CreateClient();

        /// <summary>
        /// Sort values the search accepts. "all" (the page's default) means most relevant,
        /// or latest when there is no search text.
        /// </summary>
        public static readonly string[] SortValues =
        {
            "post_date", "video_viewed", "rating", "duration", "most_commented", "most_favourited"
        };

        private readonly ILogger<NotFansAPI> _logger;

        /// <summary>
        /// Total page count for the lookup that just ran, or -1 when unknown.
        /// Read by ExternalIntegrationsModel to build the page selector.
        /// </summary>
        public int LastKnownPageCount { get; private set; } = -1;

        /// <summary>
        /// True when LastKnownPageCount came from the site's "Last" page link, false when it
        /// was inferred from a short final page.
        /// </summary>
        public bool LastPageCountIsExact { get; private set; } = false;

        public NotFansAPI(ILogger<NotFansAPI> logger)
        {
            _logger = logger;
        }

        public class PostResult
        {
            public string Id { get; set; } = "";
            public string Title { get; set; } = "";
            public string User { get; set; } = "";
            public string Service { get; set; } = "";
            public string? ThumbnailUrl { get; set; }
            public string? FirstVideoUrl { get; set; }
            public string OriginalUrl { get; set; } = "";
            public int AttachmentCount { get; set; }
            public bool HasVideo { get; set; }
            public double VideoDuration { get; set; } = 0;
            public DateTime Published { get; set; }
        }

        public static bool IsNotFansUrl(string? url) =>
            !string.IsNullOrEmpty(url) && url.Contains(Domain, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// One page of search results (or the latest uploads when the query is empty).
        /// Returns the usual sentinels: "Not Found", "End Of Posts", or "NotFans Error: ...".
        /// </summary>
        public async Task<List<PostResult>> FetchPostsAsync(string? query, string? sort, int offset)
        {
            query = (query ?? "").Trim();
            sort = SortValues.Contains(sort ?? "", StringComparer.OrdinalIgnoreCase) ? sort!.ToLowerInvariant() : "";

            int page = Math.Max(0, offset) / PageSize + 1;
            string url = BuildListingUrl(query, sort, page);

            try
            {
                _logger.LogInformation($"[NotFansAPI] Fetching '{(query.Length == 0 ? "latest updates" : query)}' (sort: {(sort.Length == 0 ? "default" : sort)}), page {page}");

                var (status, html) = await GetListingAsync(url);

                if (status == HttpStatusCode.TooManyRequests)
                {
                    return Sentinel("NotFans Error: the site is limiting searches right now. Wait a minute and try again.");
                }

                // KVS answers 404 for a page past the end
                if (status == HttpStatusCode.NotFound)
                {
                    return Sentinel(page == 1 && query.Length > 0 ? "Not Found" : "End Of Posts");
                }

                if (status != HttpStatusCode.OK || html == null)
                {
                    return Sentinel($"NotFans Error: the site answered HTTP {(int)status}.");
                }

                var doc = new HtmlDocument();
                doc.LoadHtml(html);

                var posts = ParseListing(doc);

                if (posts.Count == 0)
                {
                    return Sentinel(page == 1 && query.Length > 0 ? "Not Found" : "End Of Posts");
                }

                UpdatePageCount(doc, query, sort, page, posts.Count);

                await EnrichFromVideoPagesAsync(posts);

                return posts;
            }
            catch (Exception ex)
            {
                _logger.LogError($"[NotFansAPI] Fetch failed: {ex.Message}");
                return Sentinel($"NotFans Error: {ex.Message}");
            }
        }

        private static string BuildListingUrl(string query, string sort, int page)
        {
            if (query.Length == 0)
            {
                return page <= 1 ? $"{BaseUrl}/latest-updates/" : $"{BaseUrl}/latest-updates/{page}/";
            }

            string q = Uri.EscapeDataString(query);

            if (page <= 1 && sort.Length == 0)
            {
                return $"{BaseUrl}/search/{q}/";
            }

            return $"{BaseUrl}/search/{q}/?mode=async&function=get_block&block_id=list_videos_videos_list_search_result" +
                   $"&q={q}&category_ids=&sort_by={sort}&from_videos={page}";
        }

        /// <summary>
        /// Listing requests are spaced out and retried on 429 (the site's search limit).
        /// </summary>
        private async Task<(HttpStatusCode Status, string? Html)> GetListingAsync(string url)
        {
            HttpStatusCode lastStatus = 0;

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                await _listingGate.WaitAsync();
                try
                {
                    var wait = _lastListingRequest + ListingGap - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait);

                    using var response = await _client.GetAsync(url);
                    _lastListingRequest = DateTime.UtcNow;
                    lastStatus = response.StatusCode;

                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        return (response.StatusCode, await response.Content.ReadAsStringAsync());
                    }

                    if (response.StatusCode != HttpStatusCode.TooManyRequests)
                    {
                        return (response.StatusCode, null);
                    }
                }
                finally
                {
                    _listingGate.Release();
                }

                var backoff = TimeSpan.FromSeconds(5 * attempt);
                _logger.LogWarning($"[NotFansAPI] Rate limited (429). Retrying in {backoff.TotalSeconds:0}s (attempt {attempt}/3)...");
                await Task.Delay(backoff);
            }

            return (lastStatus, null);
        }

        private static readonly Regex VideoIdRegex = new(@"/videos/(?<id>\d+)/", RegexOptions.Compiled);

        private List<PostResult> ParseListing(HtmlDocument doc)
        {
            var results = new List<PostResult>();
            var seen = new HashSet<string>();

            // <div class="item"><a href=".../videos/{id}/{slug}/" title="..."><div class="img"><img class="thumb" src="..."></div>...
            var anchors = doc.DocumentNode.SelectNodes("//div[contains(concat(' ', normalize-space(@class), ' '), ' item ')]/a[contains(@href, '/videos/')]");
            if (anchors == null) return results;

            foreach (var a in anchors)
            {
                string href = a.GetAttributeValue("href", "");
                var m = VideoIdRegex.Match(href);
                if (!m.Success) continue;

                string id = m.Groups["id"].Value;
                if (!seen.Add(id)) continue;

                if (href.StartsWith("/")) href = BaseUrl + href;

                string title = WebUtility.HtmlDecode(a.GetAttributeValue("title", "")).Trim();
                if (string.IsNullOrEmpty(title))
                {
                    title = WebUtility.HtmlDecode(a.SelectSingleNode(".//strong[contains(@class,'title')]")?.InnerText ?? "").Trim();
                }

                var img = a.SelectSingleNode(".//img");
                string? thumb = img?.GetAttributeValue("data-original", null) ?? img?.GetAttributeValue("src", null);
                if (thumb != null && thumb.StartsWith("data:")) thumb = img?.GetAttributeValue("data-src", null);
                if (thumb != null && thumb.StartsWith("//")) thumb = "https:" + thumb;
                else if (thumb != null && thumb.StartsWith("/")) thumb = BaseUrl + thumb;

                results.Add(new PostResult
                {
                    Id = id,
                    Title = string.IsNullOrEmpty(title) ? $"NotFans video {id}" : title,
                    User = "NotFans",
                    Service = "notfans",
                    ThumbnailUrl = thumb,
                    OriginalUrl = href,
                    AttachmentCount = 1,
                    HasVideo = true
                });
            }

            return results;
        }

        private static readonly Regex PageNumberRegex = new(@"from[a-z_+]*:(?<n>\d+)|/latest-updates/(?<n>\d+)/", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private void UpdatePageCount(HtmlDocument doc, string query, string sort, int page, int returnedCount)
        {
            string key = $"{query}|{sort}";

            // The pagination block lists a window of pages plus "Last", so its highest number is the total.
            int highest = 0;
            var links = doc.DocumentNode.SelectNodes("//div[contains(@class,'pagination')]//a");
            if (links != null)
            {
                foreach (var link in links)
                {
                    string text = link.GetAttributeValue("data-parameters", "") + " " + link.GetAttributeValue("href", "");
                    foreach (Match m in PageNumberRegex.Matches(text))
                    {
                        if (int.TryParse(m.Groups["n"].Value, out int n) && n > highest) highest = n;
                    }
                }
            }

            if (highest > 0)
            {
                int total = Math.Max(highest, page);
                _pageCountCache[key] = total;
                LastKnownPageCount = total;
                LastPageCountIsExact = true;
            }
            else if (_pageCountCache.TryGetValue(key, out int cached))
            {
                LastKnownPageCount = Math.Max(cached, page);
                LastPageCountIsExact = true;
            }
            else
            {
                // No pagination at all: this is the only page
                LastKnownPageCount = page;
                LastPageCountIsExact = returnedCount < 24 || page > 1;
            }
        }

        private static readonly Regex DurationRegex = new(@"Duration:\s*<em>\s*(?<d>[\d:]+)\s*</em>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SubmittedRegex = new(@"Submitted:\s*<em>\s*(?<t>[^<]+?)\s*</em>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex VideoUrlRegex = new(@"video_url:\s*'(?<u>[^']+)'", RegexOptions.Compiled);

        /// <summary>
        /// Reads each video page for its duration, upload age and playable link, so the
        /// length filter and previews work like they do for the other sites.
        /// </summary>
        private async Task EnrichFromVideoPagesAsync(List<PostResult> posts)
        {
            var now = DateTime.Now;

            var tasks = posts.Select(async (post, index) =>
            {
                // Keeps the site's order if the upload age can't be read
                post.Published = now.AddSeconds(-index);

                await _videoPageGate.WaitAsync();
                try
                {
                    using var response = await _client.GetAsync(post.OriginalUrl);
                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.LogWarning($"[NotFansAPI] Video page {post.Id} answered HTTP {(int)response.StatusCode}.");
                        ApplyCachedInfo(post);
                        return;
                    }

                    string html = await response.Content.ReadAsStringAsync();

                    var urlMatch = VideoUrlRegex.Match(html);
                    if (urlMatch.Success)
                    {
                        string videoUrl = urlMatch.Groups["u"].Value;

                        // Some KVS sites scramble this as "function/0/..." (needs the license code to undo).
                        // NotFans doesn't today; if it starts to, skip previews instead of probing a bad link.
                        if (videoUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            post.FirstVideoUrl = videoUrl;
                        }
                    }

                    double duration = 0;
                    var durMatch = DurationRegex.Match(html);
                    if (durMatch.Success) duration = ParseDuration(durMatch.Groups["d"].Value);

                    DateTime published = post.Published;
                    var subMatch = SubmittedRegex.Match(html);
                    if (subMatch.Success && TryParseAge(subMatch.Groups["t"].Value, now, out var age)) published = age;

                    post.VideoDuration = duration;
                    post.Published = published;

                    if (duration > 0) _videoInfoCache[post.Id] = (duration, published);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"[NotFansAPI] Failed to read video page {post.Id}: {ex.Message}");
                    ApplyCachedInfo(post);
                }
                finally
                {
                    _videoPageGate.Release();
                }
            });

            await Task.WhenAll(tasks);
        }

        private static void ApplyCachedInfo(PostResult post)
        {
            if (_videoInfoCache.TryGetValue(post.Id, out var info))
            {
                post.VideoDuration = info.Duration;
                post.Published = info.Published;
            }
        }

        private static double ParseDuration(string text)
        {
            // "0:27", "16:51", "1:02:03"
            double seconds = 0;
            foreach (var part in text.Split(':'))
            {
                if (!int.TryParse(part, out int n)) return 0;
                seconds = seconds * 60 + n;
            }
            return seconds;
        }

        private static readonly Regex AgeRegex = new(@"(?<n>\d+|an?|one)\s+(?<unit>second|minute|hour|day|week|month|year)s?\s+ago", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static bool TryParseAge(string text, DateTime now, out DateTime published)
        {
            published = now;
            var m = AgeRegex.Match(text);
            if (!m.Success)
            {
                return DateTime.TryParse(text, out published);
            }

            string nText = m.Groups["n"].Value.ToLowerInvariant();
            int n = int.TryParse(nText, out int parsed) ? parsed : 1;

            published = m.Groups["unit"].Value.ToLowerInvariant() switch
            {
                "second" => now.AddSeconds(-n),
                "minute" => now.AddMinutes(-n),
                "hour" => now.AddHours(-n),
                "day" => now.AddDays(-n),
                "week" => now.AddDays(-7 * n),
                "month" => now.AddMonths(-n),
                "year" => now.AddYears(-n),
                _ => now
            };
            return true;
        }

        private static List<PostResult> Sentinel(string id) => new() { new PostResult { Id = id } };

        private static HttpClient CreateClient()
        {
            // Direct, like the Kemono lookup and the thumbnail/preview requests. The /get_file/
            // links are fetched later by ffmpeg without a proxy, so the page is read from the
            // same address in case the site ties those links to it.
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All
            };

            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
            client.DefaultRequestHeaders.Referrer = new Uri(BaseUrl + "/");
            return client;
        }
    }
}
