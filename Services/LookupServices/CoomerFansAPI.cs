using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Services.LookupServices
{
    public class CoomerFansAPI
    {
        private readonly ILogger<CoomerFansAPI> _logger;
        private const string Domain = "coomerfans.com";
        private const string ImageDomain = "coomerfans.com";

        // ─── Result Models ────────────────────────────────────────────────────────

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

        // ─── Constructor ──────────────────────────────────────────────────────────

        public CoomerFansAPI(ILogger<CoomerFansAPI> logger)
        {
            _logger = logger;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PUBLIC: FetchCreatorsAsync
        //  Tries the JSON API first; if that fails / returns HTML, falls back to
        //  scraping the homepage paginator.
        // ═════════════════════════════════════════════════════════════════════════

        public async Task<List<CreatorResult>> FetchCreatorsAsync(int offset = 0)
        {
            _logger.LogInformation("[CoomerFans] ── FetchCreatorsAsync  offset={Offset} ──", offset);

            // ── 1. Try JSON API ───────────────────────────────────────────────
            try
            {
                string apiUrl = $"https://{Domain}/api/v1/creators?o={offset}";
                _logger.LogInformation("[CoomerFans] Trying API endpoint: {Url}", apiUrl);

                using var client = BuildHttpClient();
                var response = await client.GetAsync(apiUrl);
                string raw = await response.Content.ReadAsStringAsync();

                _logger.LogInformation("[CoomerFans] API HTTP {Status} | body length={Len}",
                    (int)response.StatusCode, raw.Length);
                _logger.LogDebug("[CoomerFans] API raw (first 800 chars):\n{Snippet}",
                    raw.Length > 800 ? raw[..800] + " …[truncated]" : raw);

                if (response.StatusCode == HttpStatusCode.OK && LooksLikeJson(raw))
                {
                    // Empty array means we have gone past the last page
                    if (raw.Trim() == "[]")
                    {
                        _logger.LogInformation("[CoomerFans] API returned empty array at offset {Offset} – end of creators.", offset);
                        return new List<CreatorResult> { new() { Id = "End Of Creators" } };
                    }

                    var results = ParseCreatorsFromJson(raw);
                    _logger.LogInformation("[CoomerFans] API returned {Count} creators.", results.Count);
                    return results;
                }

                _logger.LogWarning("[CoomerFans] API did not return usable JSON (status={Status}). " +
                    "Falling back to HTML scrape.", (int)response.StatusCode);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[CoomerFans] API attempt threw: {Msg}. Falling back to HTML scrape.",
                    ex.Message);
            }

            // ── 2. HTML scrape fallback ───────────────────────────────────────
            return await ScrapeCreatorsFromHtmlAsync(offset);
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PUBLIC: FetchPostsAsync
        //  Tries the JSON API first; falls back to scraping the creator page.
        // ═════════════════════════════════════════════════════════════════════════

        public async Task<List<PostResult>> FetchPostsAsync(string serviceType, string searchUser, int offset)
        {
            _logger.LogInformation(
                "[CoomerFans] ── FetchPostsAsync  service={Service} user={User} offset={Offset} ──",
                serviceType, searchUser, offset);

            // ── 1. Try JSON API ───────────────────────────────────────────────
            try
            {
                string apiUrl = BuildPostApiUrl(serviceType, searchUser, offset);
                _logger.LogInformation("[CoomerFans] Trying API endpoint: {Url}", apiUrl);

                using var client = BuildHttpClient();
                var response = await client.GetAsync(apiUrl);
                string raw = await response.Content.ReadAsStringAsync();

                _logger.LogInformation("[CoomerFans] API HTTP {Status} | body length={Len}",
                    (int)response.StatusCode, raw.Length);
                _logger.LogDebug("[CoomerFans] API raw (first 800 chars):\n{Snippet}",
                    raw.Length > 800 ? raw[..800] + " …[truncated]" : raw);

                if (response.StatusCode == HttpStatusCode.OK && LooksLikeJson(raw))
                {
                    if (raw.Contains("Not Found"))
                        return new List<PostResult> { new() { Id = "Not Found" } };

                    if (Regex.IsMatch(raw, @"Offset \d+ is bigger than total", RegexOptions.IgnoreCase))
                        return new List<PostResult> { new() { Id = "End Of Posts" } };

                    var results = ParsePostsFromJson(raw, serviceType, searchUser);
                    _logger.LogInformation("[CoomerFans] API returned {Count} posts.", results.Count);
                    return results;
                }

                _logger.LogWarning("[CoomerFans] API did not return usable JSON (status={Status}). " +
                    "Falling back to HTML scrape.", (int)response.StatusCode);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[CoomerFans] API attempt threw: {Msg}. Falling back to HTML scrape.",
                    ex.Message);
            }

            // ── 2. HTML scrape fallback ───────────────────────────────────────
            if (!string.IsNullOrWhiteSpace(searchUser) && serviceType != "all")
                return await ScrapePostsFromCreatorPageAsync(serviceType, searchUser, offset);

            _logger.LogWarning("[CoomerFans] No user specified and API failed – cannot scrape global feed.");
            return new List<PostResult>();
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: HTML scraper – Creators  (from homepage paginator)
        // ═════════════════════════════════════════════════════════════════════════

        private async Task<List<CreatorResult>> ScrapeCreatorsFromHtmlAsync(int offset)
        {
            int pageNum = (offset / 50) + 1;
            string url = pageNum == 1
                ? $"https://{Domain}/"
                : $"https://{Domain}/?page={pageNum}";

            _logger.LogInformation("[CoomerFans] Scraping creators from: {Url}", url);

            IBrowser browser = null;
            try
            {
                await new BrowserFetcher().DownloadAsync();
                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
                });

                await using var page = await browser.NewPageAsync();
                await SetPageDefaults(page);

                var navResponse = await page.GoToAsync(url,
                    new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded } });

                string html = await page.GetContentAsync();
                _logger.LogInformation("[CoomerFans] Creator page HTTP {Status} | HTML length={Len}",
                    navResponse.Status, html.Length);
                _logger.LogDebug("[CoomerFans] Creator HTML (first 1200 chars):\n{Snippet}",
                    html.Length > 1200 ? html[..1200] + " …" : html);

                var creators = ParseCreatorsFromHtml(html);
                _logger.LogInformation("[CoomerFans] Scraped {Count} creators from HTML.", creators.Count);

                if (creators.Count == 0 && pageNum > 1)
                {
                    _logger.LogInformation("[CoomerFans] No creators on page {Page} – end of list.", pageNum);
                    return new List<CreatorResult> { new() { Id = "End Of Creators" } };
                }

                return creators;
            }
            catch (Exception ex)
            {
                _logger.LogError("[CoomerFans] ScrapeCreatorsFromHtml error: {Msg}", ex.Message);
                return new List<CreatorResult>();
            }
            finally
            {
                if (browser != null) await browser.CloseAsync();
            }
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: HTML scraper – Posts  (from /u/{service}/{id}/{name})
        // ═════════════════════════════════════════════════════════════════════════

        private async Task<List<PostResult>> ScrapePostsFromCreatorPageAsync(
            string service, string userId, int offset)
        {
            int pageNum = (offset / 50) + 1;
            string baseUrl = $"https://{Domain}/u/{service}/{userId}";
            string pageUrl = pageNum == 1 ? baseUrl : $"{baseUrl}?page={pageNum}";

            _logger.LogInformation("[CoomerFans] Scraping posts from: {Url}", pageUrl);

            IBrowser browser = null;
            try
            {
                await new BrowserFetcher().DownloadAsync();
                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
                });

                await using var page = await browser.NewPageAsync();
                await SetPageDefaults(page);

                var navResponse = await page.GoToAsync(pageUrl,
                    new NavigationOptions
                    {
                        WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                        Timeout = 30_000
                    });

                string finalUrl = page.Url;
                string html = await page.GetContentAsync();

                _logger.LogInformation(
                    "[CoomerFans] Posts page HTTP {Status} | final URL={Url} | HTML length={Len}",
                    navResponse.Status, finalUrl, html.Length);
                _logger.LogDebug("[CoomerFans] Posts HTML (first 1200 chars):\n{Snippet}",
                    html.Length > 1200 ? html[..1200] + " …" : html);

                if (navResponse.Status == HttpStatusCode.NotFound || html.Contains("Not Found"))
                {
                    _logger.LogWarning("[CoomerFans] Creator page returned 404 for user={User}", userId);
                    return new List<PostResult> { new() { Id = "Not Found" } };
                }

                var posts = ParsePostsFromCreatorHtml(html, service, userId, finalUrl);
                _logger.LogInformation("[CoomerFans] Scraped {Count} posts from HTML.", posts.Count);

                if (posts.Count == 0 && pageNum > 1)
                    return new List<PostResult> { new() { Id = "End Of Posts" } };

                return posts;
            }
            catch (Exception ex)
            {
                _logger.LogError("[CoomerFans] ScrapePostsFromCreatorPage error: {Msg}", ex.Message);
                return new List<PostResult>();
            }
            finally
            {
                if (browser != null) await browser.CloseAsync();
            }
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: JSON parsers
        // ═════════════════════════════════════════════════════════════════════════

        private List<CreatorResult> ParseCreatorsFromJson(string json)
        {
            JsonNode root;
            try { root = JsonNode.Parse(json); }
            catch (Exception ex)
            {
                _logger.LogError("[CoomerFans] Failed to parse creators JSON: {Msg}", ex.Message);
                return new List<CreatorResult>();
            }

            JsonArray arr = root as JsonArray
                ?? root?["creators"] as JsonArray
                ?? root?["results"] as JsonArray;

            if (arr == null)
            {
                _logger.LogWarning("[CoomerFans] No JSON array found in creators response. " +
                    "Root type={T}", root?.GetType().Name);
                return new List<CreatorResult>();
            }

            _logger.LogInformation("[CoomerFans] Parsing {Count} creator nodes from JSON.", arr.Count);

            var bag = new ConcurrentBag<CreatorResult>();
            Parallel.ForEach(arr,
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                node =>
                {
                    try
                    {
                        string id = node["id"]?.ToString();
                        string service = node["service"]?.ToString();

                        bag.Add(new CreatorResult
                        {
                            Id = id,
                            Name = node["name"]?.ToString() ?? id,
                            Service = service,
                            ProfileIconUrl = $"https://{ImageDomain}/istorage/{id}.jpg",
                            Updated = ParseUnixOrDate(node["updated"]?.ToString()),
                            Indexed = ParseUnixOrDate(node["indexed"]?.ToString()),
                            Favorited = int.TryParse(node["favorited"]?.ToString(), out int f) ? f : 0
                        });
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("[CoomerFans] Failed to parse creator node: {Msg}", ex.Message);
                    }
                });

            return bag.ToList();
        }

        private List<PostResult> ParsePostsFromJson(string json, string serviceType, string searchUser)
        {
            JsonNode root;
            try { root = JsonNode.Parse(json); }
            catch (Exception ex)
            {
                _logger.LogError("[CoomerFans] Failed to parse posts JSON: {Msg}", ex.Message);
                return new List<PostResult>();
            }

            JsonArray arr = root as JsonArray
                ?? root?["posts"] as JsonArray
                ?? root?["results"] as JsonArray;

            if (arr == null)
            {
                _logger.LogWarning("[CoomerFans] No JSON array found in posts response. " +
                    "Root type={T}", root?.GetType().Name);
                return new List<PostResult>();
            }

            _logger.LogInformation("[CoomerFans] Parsing {Count} post nodes from JSON.", arr.Count);

            var bag = new ConcurrentBag<PostResult>();
            Parallel.ForEach(arr,
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                node =>
                {
                    try
                    {
                        string service = node["service"]?.ToString() ?? serviceType;
                        string userId = node["user"]?.ToString() ?? searchUser;
                        string postId = node["id"]?.ToString();

                        var post = new PostResult
                        {
                            Id = postId,
                            Title = node["title"]?.ToString() ?? "Untitled",
                            User = userId,
                            Service = service,
                            Published = ParseUnixOrDate(node["published"]?.ToString()),
                            AttachmentCount = node["attachments"]?.AsArray().Count ?? 0,
                            OriginalUrl = $"https://{Domain}/p/{postId}"
                        };

                        ExtractMedia(node, post);
                        bag.Add(post);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("[CoomerFans] Failed to parse post node: {Msg}", ex.Message);
                    }
                });

            return bag.OrderByDescending(x => x.Published).ToList();
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: HTML parsers
        // ═════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Parses the homepage / paginated creator listing.
        /// DOM pattern from live site:
        ///    <div class="thumb">
        ///       <a href="/u/onlyfans/199352/contessafarts">
        ///         <img src="/istorage/199352.jpg">
        ///         <p>contessafarts</p>
        ///       </a>
        ///       <a class="th-tag">onlyfans</a>
        ///    </div>
        /// </summary>
        private List<CreatorResult> ParseCreatorsFromHtml(string html)
        {
            var results = new List<CreatorResult>();

            var thumbMatches = Regex.Matches(html,
                @"<div[^>]+class=""thumb""[^>]*>(.*?)</div>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);

            _logger.LogInformation("[CoomerFans] HTML creator regex found {Count} thumb blocks.",
                thumbMatches.Count);

            foreach (Match m in thumbMatches)
            {
                try
                {
                    string block = m.Groups[1].Value;

                    // href="/u/{service}/{id}/{name}"
                    var hrefMatch = Regex.Match(block,
                        @"href=""/u/(?<service>[^/]+)/(?<id>[^/]+)/(?<name>[^""]+)""",
                        RegexOptions.IgnoreCase);
                    if (!hrefMatch.Success) continue;

                    string service = hrefMatch.Groups["service"].Value;
                    string id = hrefMatch.Groups["id"].Value;
                    string name = hrefMatch.Groups["name"].Value;

                    var iconMatch = Regex.Match(block,
                        @"src=""(?<url>[^""]*istorage[^""]+)""", RegexOptions.IgnoreCase);
                    string iconUrl = iconMatch.Success
                        ? EnsureAbsolute(iconMatch.Groups["url"].Value)
                        : $"https://{ImageDomain}/istorage/{id}.jpg";

                    results.Add(new CreatorResult
                    {
                        Id = id,
                        Name = WebUtility.HtmlDecode(name),
                        Service = service,
                        ProfileIconUrl = iconUrl,
                        Updated = DateTime.MinValue,
                        Indexed = DateTime.MinValue,
                        Favorited = 0
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("[CoomerFans] Failed to parse creator thumb block: {Msg}", ex.Message);
                }
            }

            return results;
        }

        /// <summary>
        /// Parses a creator's post listing page.
        /// Looks for /p/{postId} links first, then /u/…/{postId} as fallback.
        /// </summary>
        private List<PostResult> ParsePostsFromCreatorHtml(
            string html, string service, string userId, string pageUrl)
        {
            var results = new List<PostResult>();

            // Resolve display username from final redirected URL
            var urlSlugMatch = Regex.Match(pageUrl,
                @"/u/[^/]+/[^/]+/(?<slug>[^/?#]+)", RegexOptions.IgnoreCase);
            string username = urlSlugMatch.Success
                ? urlSlugMatch.Groups["slug"].Value
                : userId;

            // ── Pattern A: /p/{postId} ────────────────────────────────────────
            var postLinks = Regex.Matches(html,
                @"href=""/p/(?<postId>[^""?#/]+)""", RegexOptions.IgnoreCase);

            _logger.LogInformation("[CoomerFans] Post HTML Pattern A (/p/) found {Count} links.",
                postLinks.Count);

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var postNodes = new List<(string postId, string blockHtml)>();

            foreach (Match m in postLinks)
            {
                string pid = m.Groups["postId"].Value;
                if (seenIds.Add(pid))
                    postNodes.Add((pid, ExtractBlockAround(html, m.Index, 2000)));
            }

            // ── Pattern B: /u/{service}/{id}/{name}/{postId} ──────────────────
            if (postNodes.Count == 0)
            {
                var patternB = Regex.Matches(html,
                    @"href=""/u/[^/]+/[^/]+/[^/]+/(?<postId>[^""?#/]+)""",
                    RegexOptions.IgnoreCase);

                _logger.LogInformation("[CoomerFans] Post HTML Pattern B (/u/…) found {Count} links.",
                    patternB.Count);

                foreach (Match m in patternB)
                {
                    string pid = m.Groups["postId"].Value;
                    if (seenIds.Add(pid))
                        postNodes.Add((pid, ExtractBlockAround(html, m.Index, 2000)));
                }
            }

            if (postNodes.Count == 0)
            {
                _logger.LogWarning("[CoomerFans] Could not find any post links in creator HTML. " +
                    "The page structure may have changed – review the Debug HTML log above.");
                return results;
            }

            foreach (var (postId, block) in postNodes)
            {
                try
                {
                    string postUrl = $"https://{Domain}/p/{postId}";

                    var imgMatch = Regex.Match(block,
                        @"<img[^>]+src=""(?<src>[^""]+)""", RegexOptions.IgnoreCase);
                    string thumbnail = imgMatch.Success
                        ? EnsureAbsolute(imgMatch.Groups["src"].Value)
                        : string.Empty;

                    string videoUrl = ExtractFirstVideoFromBlock(block);
                    int attCount = Math.Max(1, Regex.Matches(block,
                        @"\.(jpg|jpeg|png|webp|gif|mp4|webm|mkv|mov)",
                        RegexOptions.IgnoreCase).Count);

                    string title = ExtractTitle(block) ?? $"{username} – Post {postId}";
                    DateTime pubDate = ExtractDate(block);

                    results.Add(new PostResult
                    {
                        Id = postId,
                        Title = WebUtility.HtmlDecode(title),
                        User = userId,
                        Service = service,
                        ThumbnailUrl = thumbnail,
                        FirstVideoUrl = videoUrl,
                        OriginalUrl = postUrl,
                        AttachmentCount = attCount,
                        HasVideo = !string.IsNullOrEmpty(videoUrl),
                        Published = pubDate
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("[CoomerFans] Failed to parse post block (id={Id}): {Msg}",
                        postId, ex.Message);
                }
            }

            return results.OrderByDescending(x => x.Published).ToList();
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: Helpers
        // ═════════════════════════════════════════════════════════════════════════

        private void ExtractMedia(JsonNode node, PostResult post)
        {
            string thumbnailUrl = null;
            string firstVideoUrl = null;

            var fileNode = node["file"];
            if (fileNode != null)
            {
                string path = fileNode["path"]?.ToString();
                if (IsImage(path) && thumbnailUrl == null) thumbnailUrl = $"https://{Domain}/data{path}";
                if (IsVideo(path) && firstVideoUrl == null) firstVideoUrl = $"https://{Domain}/data{path}";
            }

            var atts = node["attachments"]?.AsArray();
            if (atts != null)
            {
                foreach (var att in atts)
                {
                    string path = att["path"]?.ToString();
                    if (IsImage(path) && thumbnailUrl == null) thumbnailUrl = $"https://{Domain}/data{path}";
                    if (IsVideo(path) && firstVideoUrl == null) firstVideoUrl = $"https://{Domain}/data{path}";
                }
            }

            post.HasVideo = firstVideoUrl != null;
            post.FirstVideoUrl = firstVideoUrl;
            post.ThumbnailUrl = thumbnailUrl ?? firstVideoUrl;
        }

        private static string BuildPostApiUrl(string serviceType, string searchUser, int offset)
        {
            bool isUserFeed = !string.IsNullOrWhiteSpace(searchUser) && serviceType != "all";

            if (isUserFeed)
            {
                string url = $"https://{Domain}/api/v1/{serviceType}/user/{searchUser}/posts";
                if (offset > 0) url += $"?o={offset}";
                return url;
            }
            else
            {
                string url = $"https://{Domain}/api/v1/posts?o={offset}";
                if (!string.IsNullOrWhiteSpace(searchUser)) url += $"&q={searchUser}";
                return url;
            }
        }

        private static HttpClient BuildHttpClient()
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.All
            };

            var client = new HttpClient(handler);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));
            client.DefaultRequestHeaders.Referrer = new Uri($"https://{Domain}/");
            return client;
        }

        private static async Task SetPageDefaults(IPage page)
        {
            await page.SetUserAgentAsync(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            // No cookies – site requires none
        }

        private static bool LooksLikeJson(string s)
        {
            string t = s.TrimStart();
            return t.StartsWith("[") || t.StartsWith("{");
        }

        private static DateTime ParseUnixOrDate(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return DateTime.MinValue;
            if (long.TryParse(raw, out long unix))
                return DateTimeOffset.FromUnixTimeSeconds(unix).DateTime;
            if (DateTime.TryParse(raw, out DateTime dt))
                return dt;
            return DateTime.MinValue;
        }

        private static bool IsImage(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext = Path.GetExtension(path.Split('?')[0]).ToLower();
            return new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif" }.Contains(ext);
        }

        private static bool IsVideo(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext = Path.GetExtension(path.Split('?')[0]).ToLower();
            return new[] { ".mp4", ".mkv", ".webm", ".mov", ".m4v" }.Contains(ext);
        }

        private string EnsureAbsolute(string url)
        {
            if (url.StartsWith("http")) return url;
            if (url.StartsWith("//")) return "https:" + url;
            if (url.StartsWith("/")) return $"https://{Domain}{url}";
            return url;
        }

        private static string ExtractBlockAround(string html, int matchIndex, int windowSize)
        {
            int start = Math.Max(0, matchIndex - 100);
            int end = Math.Min(html.Length, matchIndex + windowSize);
            return html[start..end];
        }

        private string ExtractFirstVideoFromBlock(string block)
        {
            var m = Regex.Match(block,
                @"(?:src|href)=""(?<url>[^""]+\.(?:mp4|webm|mkv|mov|m4v)[^""]*)""",
                RegexOptions.IgnoreCase);
            return m.Success ? EnsureAbsolute(m.Groups["url"].Value) : null;
        }

        private static string ExtractTitle(string block)
        {
            var m = Regex.Match(block,
                @"<h[123][^>]*>\s*(?<t>[^<]{1,150})\s*</h[123]>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups["t"].Value.Trim();

            m = Regex.Match(block, @"title=""(?<t>[^""]{1,150})""", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups["t"].Value.Trim();

            m = Regex.Match(block, @"alt=""(?<t>[^""]{1,150})""", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups["t"].Value.Trim() : null;
        }

        private static DateTime ExtractDate(string block)
        {
            var m = Regex.Match(block,
                @"(?:datetime|data-date)=""(?<d>[^""]+)""", RegexOptions.IgnoreCase);
            if (m.Success && DateTime.TryParse(m.Groups["d"].Value, out DateTime dt))
                return dt;

            m = Regex.Match(block, @"\b(?<d>\d{4}-\d{2}-\d{2})\b");
            if (m.Success && DateTime.TryParse(m.Groups["d"].Value, out dt))
                return dt;

            return DateTime.Now;
        }

        public string GetDomain() => Domain;
    }
}