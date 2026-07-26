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

        // Static caches survive across the per-request `new CoomerFansAPI(...)` instances.
        //   _idToName   : "service/id"   -> raw name slug   (for building /u/ URLs)
        //   _nameToId   : "service/name" -> id              (if the user typed a name)
        //   _postMedia  : "service/id/postId" -> resolved media (avoids re-hitting detail pages)
        private static readonly ConcurrentDictionary<string, string> _idToName =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, string> _nameToId =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, (string video, string image, int count)> _postMedia =
            new(StringComparer.OrdinalIgnoreCase);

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
        //  coomerfans has NO JSON API, so we scrape the homepage listing and follow
        //  the site's OWN pagination links page by page (scheme-agnostic). Returns
        //  the aggregated list; the caller caches it once and paginates client-side.
        //  Every card's real /u/{service}/{id}/{name} href is captured so the name
        //  slug is available later for post lookups.
        // ═════════════════════════════════════════════════════════════════════════

        public async Task<List<CreatorResult>> FetchCreatorsAsync(int offset = 0)
        {
            _logger.LogInformation("[CoomerFans] ── FetchCreatorsAsync (scrape all pages) ──");

            var aggregate = new List<CreatorResult>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visitedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            const int maxPages = 40; // safety cap – keeps us well under the caller's 3-min timeout
            string currentUrl = $"https://{Domain}/";
            int pageNum = 0;

            while (currentUrl != null && pageNum < maxPages)
            {
                if (!visitedUrls.Add(currentUrl)) break; // loop guard

                var res = await GetHtmlAsync(currentUrl);
                if (res.html == null) break;

                var pageCreators = ParseCreatorsFromHtml(res.html);

                int added = 0;
                foreach (var c in pageCreators)
                {
                    string key = $"{c.Service}/{c.Id}";
                    if (seen.Add(key)) { aggregate.Add(c); added++; }
                }

                pageNum++;
                _logger.LogInformation(
                    "[CoomerFans] Creators page {Page} ({Url}): {Cards} cards, +{Added} new (total {Total}).",
                    pageNum, currentUrl, pageCreators.Count, added, aggregate.Count);

                if (pageCreators.Count == 0) break;

                currentUrl = FindNextPageUrl(res.html, currentUrl);
            }

            _logger.LogInformation("[CoomerFans] FetchCreators finished: {Total} creators across {Pages} pages.",
                aggregate.Count, pageNum);

            return aggregate;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PUBLIC: FetchPostsAsync  (3-arg signature unchanged for the caller)
        //  Resolves the required name slug from the creator cache, then scrapes the
        //  creator's post listing and enriches each post with real media info so
        //  HasVideo / FirstVideoUrl are accurate (this is what makes "Videos only"
        //  and video previews work).
        // ═════════════════════════════════════════════════════════════════════════

        public async Task<List<PostResult>> FetchPostsAsync(string serviceType, string searchUser, int offset)
        {
            _logger.LogInformation(
                "[CoomerFans] ── FetchPostsAsync  service={Service} user={User} offset={Offset} ──",
                serviceType, searchUser, offset);

            if (string.IsNullOrWhiteSpace(searchUser))
            {
                _logger.LogWarning("[CoomerFans] No user/id supplied – coomerfans has no global post feed.");
                return new List<PostResult>();
            }

            // Resolve (service, id, name). serviceType may be "all" – in that case we
            // hunt across every cached service for a matching id or name.
            var resolved = await ResolveCreatorAsync(serviceType, searchUser);

            if (resolved.name == null)
            {
                _logger.LogWarning(
                    "[CoomerFans] Could not resolve the name slug for {Service}/{User}. " +
                    "Browse the Artists list for this creator first so the name is cached.",
                    serviceType, searchUser);
                return new List<PostResult> { new() { Id = "Not Found" } };
            }

            return await ScrapeCreatorPostsAsync(resolved.service, resolved.id, resolved.name, offset);
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: creator-name resolution
        // ═════════════════════════════════════════════════════════════════════════

        private async Task<(string service, string id, string name)> ResolveCreatorAsync(
            string serviceType, string searchUser)
        {
            bool anyService = string.IsNullOrWhiteSpace(serviceType) ||
                              serviceType.Equals("all", StringComparison.OrdinalIgnoreCase);

            // ── 1. In-memory static cache (populated while browsing Artists) ───
            if (!anyService)
            {
                if (_idToName.TryGetValue($"{serviceType}/{searchUser}", out var nameById))
                    return (serviceType, searchUser, nameById);

                if (_nameToId.TryGetValue($"{serviceType}/{searchUser}", out var idByName))
                    return (serviceType, idByName, searchUser);
            }
            else
            {
                foreach (var kvp in _idToName)
                {
                    var parts = kvp.Key.Split('/', 2);
                    if (parts.Length == 2 && parts[1].Equals(searchUser, StringComparison.OrdinalIgnoreCase))
                        return (parts[0], searchUser, kvp.Value);
                }
                foreach (var kvp in _nameToId)
                {
                    var parts = kvp.Key.Split('/', 2);
                    if (parts.Length == 2 && parts[1].Equals(searchUser, StringComparison.OrdinalIgnoreCase))
                        return (parts[0], kvp.Value, parts[1]);
                }
            }

            // ── 2. On-disk creators cache written by ExternalIntegrationsModel ─
            var fromDisk = await ResolveFromDiskCacheAsync(serviceType, searchUser, anyService);
            if (fromDisk.name != null) return fromDisk;

            return (serviceType, searchUser, null);
        }

        private async Task<(string service, string id, string name)> ResolveFromDiskCacheAsync(
            string serviceType, string searchUser, bool anyService)
        {
            try
            {
                string path = Path.Combine(
                    Directory.GetCurrentDirectory(), "wwwroot",
                    "ExternalIntegrationCache", $"Feed_{Domain}_Creators.json");

                if (!File.Exists(path)) return (serviceType, searchUser, null);

                string json = await File.ReadAllTextAsync(path);
                if (JsonNode.Parse(json) is not JsonArray arr) return (serviceType, searchUser, null);

                foreach (var node in arr)
                {
                    string svc = node?["Service"]?.ToString() ?? node?["service"]?.ToString();
                    string id = node?["Id"]?.ToString() ?? node?["id"]?.ToString();
                    string name = node?["Name"]?.ToString() ?? node?["name"]?.ToString();
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;

                    if (!anyService && !string.Equals(svc, serviceType, StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool match = id.Equals(searchUser, StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals(searchUser, StringComparison.OrdinalIgnoreCase);
                    if (!match) continue;

                    // Repopulate the static caches for next time.
                    if (!string.IsNullOrEmpty(svc))
                    {
                        _idToName[$"{svc}/{id}"] = name;
                        _nameToId[$"{svc}/{name}"] = id;
                    }

                    return (svc ?? serviceType, id, name);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[CoomerFans] Disk creator-cache lookup failed: {Msg}", ex.Message);
            }

            return (serviceType, searchUser, null);
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: scrape a creator's posts (follows the site's own pagination)
        // ═════════════════════════════════════════════════════════════════════════

        private async Task<List<PostResult>> ScrapeCreatorPostsAsync(
            string service, string id, string name, int offset)
        {
            int targetPageIndex = Math.Max(0, offset / 50); // the model advances Offset in steps of 50
            string url = $"https://{Domain}/u/{service}/{id}/{name}";
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string html = null;

            _logger.LogInformation("[CoomerFans] Scraping posts for {Service}/{Id}/{Name} (target page {Page}).",
                service, id, name, targetPageIndex + 1);

            // Walk forward one page at a time until we land on the requested page.
            for (int page = 0; page <= targetPageIndex; page++)
            {
                if (url == null || !visited.Add(url))
                    return new List<PostResult> { new() { Id = "End Of Posts" } };

                var res = await GetHtmlAsync(url);

                if (res.status == HttpStatusCode.NotFound ||
                    res.html == null ||
                    (res.html.Length < 400 && res.html.Contains("Not Found")))
                {
                    _logger.LogWarning("[CoomerFans] Creator page returned Not Found ({Url}).", url);
                    return page == 0
                        ? new List<PostResult> { new() { Id = "Not Found" } }
                        : new List<PostResult> { new() { Id = "End Of Posts" } };
                }

                html = res.html;

                if (page < targetPageIndex)
                {
                    string next = FindNextPageUrl(html, url);
                    if (next == null)
                    {
                        _logger.LogInformation("[CoomerFans] No further pages before reaching offset {Offset}.", offset);
                        return new List<PostResult> { new() { Id = "End Of Posts" } };
                    }
                    url = next;
                }
            }

            var posts = ParsePostsFromCreatorHtml(html, service, id, name, url);

            if (posts.Count == 0)
            {
                return offset == 0
                    ? new List<PostResult> { new() { Id = "Not Found" } }
                    : new List<PostResult> { new() { Id = "End Of Posts" } };
            }

            // Enrich each post with real media so HasVideo / FirstVideoUrl are correct.
            await EnrichPostMediaAsync(posts, service, id);

            return posts.OrderByDescending(x => x.Published).ToList();
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: per-post media enrichment (visits /p/{postId}/{userId}/{service})
        // ═════════════════════════════════════════════════════════════════════════

        private async Task EnrichPostMediaAsync(List<PostResult> posts, string service, string userId)
        {
            var sem = new SemaphoreSlim(6);

            var tasks = posts.Select(async post =>
            {
                string key = $"{service}/{userId}/{post.Id}";

                if (_postMedia.TryGetValue(key, out var cached))
                {
                    ApplyMedia(post, cached);
                    return;
                }

                await sem.WaitAsync();
                try
                {
                    string detailUrl = $"https://{Domain}/p/{post.Id}/{userId}/{service}";
                    var res = await GetHtmlAsync(detailUrl);

                    if (res.html != null && res.status == HttpStatusCode.OK)
                    {
                        var media = ExtractMediaFromDetail(res.html);
                        _postMedia[key] = media;
                        ApplyMedia(post, media);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("[CoomerFans] Media enrich failed for post {Id}: {Msg}", post.Id, ex.Message);
                }
                finally
                {
                    sem.Release();
                }
            });

            await Task.WhenAll(tasks);

            _logger.LogInformation("[CoomerFans] Enriched {Count} posts ({Videos} with video).",
                posts.Count, posts.Count(p => p.HasVideo));
        }

        private void ApplyMedia(PostResult post, (string video, string image, int count) media)
        {
            post.FirstVideoUrl = media.video;
            post.HasVideo = !string.IsNullOrEmpty(media.video);

            // Keep the (fast-loading) card thumbnail if we already have one;
            // otherwise fall back to a detail image, or the video (proxy makes a frame).
            if (string.IsNullOrEmpty(post.ThumbnailUrl))
                post.ThumbnailUrl = media.image ?? media.video;

            post.AttachmentCount = Math.Max(post.AttachmentCount, media.count);
        }

        private (string video, string image, int count) ExtractMediaFromDetail(string html)
        {
            string video = null;
            string image = null;
            int count = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var matches = Regex.Matches(html,
                @"(?:href|src)=""(?<u>[^""]+\.(?:mp4|m4v|webm|mkv|mov|jpg|jpeg|png|webp|gif)[^""]*)""",
                RegexOptions.IgnoreCase);

            foreach (Match m in matches)
            {
                string u = EnsureAbsolute(WebUtility.HtmlDecode(m.Groups["u"].Value));

                // Skip site chrome / icons that aren't post attachments.
                if (u.Contains("/static/", StringComparison.OrdinalIgnoreCase) ||
                    u.Contains("/assets/", StringComparison.OrdinalIgnoreCase) ||
                    u.Contains("/icons/", StringComparison.OrdinalIgnoreCase) ||
                    u.Contains("favicon", StringComparison.OrdinalIgnoreCase) ||
                    u.Contains("/istorage/", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!seen.Add(u)) continue;

                if (IsVideo(u)) { count++; video ??= u; }
                else if (IsImage(u)) { count++; image ??= u; }
            }

            return (video, image, Math.Max(1, count));
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: HTML fetch  (HttpClient first – no Cloudflare here – then browser)
        // ═════════════════════════════════════════════════════════════════════════

        private async Task<(string html, HttpStatusCode status)> GetHtmlAsync(string url)
        {
            // ── Fast path: plain HttpClient ───────────────────────────────────
            try
            {
                using var client = BuildHttpClient();
                var resp = await client.GetAsync(url);
                string body = await resp.Content.ReadAsStringAsync();

                _logger.LogInformation("[CoomerFans] HttpClient {Status} | {Url} | len={Len}",
                    (int)resp.StatusCode, url, body.Length);

                if (resp.StatusCode == HttpStatusCode.NotFound)
                    return (body, HttpStatusCode.NotFound);

                // Server-rendered pages come back complete – trust anything reasonably sized.
                if (resp.StatusCode == HttpStatusCode.OK && body.Length > 500)
                    return (body, HttpStatusCode.OK);

                _logger.LogWarning("[CoomerFans] HttpClient body too small/odd – trying browser for {Url}.", url);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[CoomerFans] HttpClient error for {Url}: {Msg}. Trying browser.", url, ex.Message);
            }

            // ── Fallback: headless browser (handles any JS-rendered page) ──────
            try
            {
                var result = await WithBrowserAsync(browser => NavigateAsync(browser, url));
                _logger.LogInformation("[CoomerFans] Browser {Status} | {Url} | len={Len}",
                    (int)result.status, url, result.html?.Length ?? 0);
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[CoomerFans] Browser fetch failed for {Url}: {Msg}", url, ex.Message);
                return (null, HttpStatusCode.InternalServerError);
            }
        }

        private async Task<T> WithBrowserAsync<T>(Func<IBrowser, Task<T>> work)
        {
            IBrowser browser = null;
            try
            {
                await new BrowserFetcher().DownloadAsync();
                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
                });

                return await work(browser);
            }
            finally
            {
                if (browser != null) await browser.CloseAsync();
            }
        }

        private async Task<(string html, HttpStatusCode status)> NavigateAsync(IBrowser browser, string url)
        {
            await using var page = await browser.NewPageAsync();
            await SetPageDefaults(page);

            var nav = await page.GoToAsync(url, new NavigationOptions
            {
                WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                Timeout = 30_000
            });

            string html = await page.GetContentAsync();
            return (html, nav?.Status ?? HttpStatusCode.OK);
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: pagination – follow the site's own "next page" link
        // ═════════════════════════════════════════════════════════════════════════

        private string FindNextPageUrl(string html, string currentUrl)
        {
            // 1. Explicit rel="next" if present.
            var relNext = Regex.Match(html,
                @"<a[^>]+rel=""next""[^>]+href=""(?<h>[^""]+)""", RegexOptions.IgnoreCase);
            if (!relNext.Success)
                relNext = Regex.Match(html,
                    @"<a[^>]+href=""(?<h>[^""]+)""[^>]+rel=""next""", RegexOptions.IgnoreCase);
            if (relNext.Success)
                return EnsureAbsolute(WebUtility.HtmlDecode(relNext.Groups["h"].Value));

            // 2. Otherwise scan pagination links for an ?o= or ?page= param and pick
            //    the smallest value strictly greater than the current one.
            int? currentVal = ExtractPaginationValue(currentUrl, out string currentParam);

            var candidates = new List<(string param, int val, string href)>();
            foreach (Match m in Regex.Matches(html,
                @"href=""(?<h>[^""]*[?&](?<p>o|page)=(?<v>\d+)[^""]*)""", RegexOptions.IgnoreCase))
            {
                if (int.TryParse(m.Groups["v"].Value, out int v))
                    candidates.Add((m.Groups["p"].Value.ToLowerInvariant(), v,
                        WebUtility.HtmlDecode(m.Groups["h"].Value)));
            }

            if (candidates.Count == 0) return null;

            // Determine the active scheme (o vs page).
            string scheme = currentParam ?? candidates
                .GroupBy(c => c.param)
                .OrderByDescending(g => g.Count())
                .First().Key;

            // Baseline: page-1 is o=0 for offset schemes, page=1 for page schemes.
            int baseline = currentVal ?? (scheme == "page" ? 1 : 0);

            var next = candidates
                .Where(c => c.param == scheme && c.val > baseline)
                .OrderBy(c => c.val)
                .FirstOrDefault();

            return next.href == null ? null : EnsureAbsolute(next.href);
        }

        private static int? ExtractPaginationValue(string url, out string param)
        {
            var m = Regex.Match(url, @"[?&](?<p>o|page)=(?<v>\d+)", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups["v"].Value, out int v))
            {
                param = m.Groups["p"].Value.ToLowerInvariant();
                return v;
            }
            param = null;
            return null;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: HTML parsers
        // ═════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Parses the homepage / paginated creator listing and CAPTURES the real
        /// /u/{service}/{id}/{name} href so the name slug is remembered for later
        /// post lookups.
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
                    string rawName = hrefMatch.Groups["name"].Value; // keep raw slug for URLs

                    // Remember the id <-> name mapping for FetchPostsAsync.
                    _idToName[$"{service}/{id}"] = rawName;
                    _nameToId[$"{service}/{rawName}"] = id;

                    var iconMatch = Regex.Match(block,
                        @"src=""(?<url>[^""]*istorage[^""]+)""", RegexOptions.IgnoreCase);
                    string iconUrl = iconMatch.Success
                        ? EnsureAbsolute(iconMatch.Groups["url"].Value)
                        : $"https://{ImageDomain}/istorage/{id}.jpg";

                    results.Add(new CreatorResult
                    {
                        Id = id,
                        Name = WebUtility.HtmlDecode(rawName),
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
        /// Parses a creator's post listing page into post stubs. Media/video info is
        /// filled in afterwards by EnrichPostMediaAsync (the listing card can't tell
        /// us whether a post is a video).
        ///
        /// Real markup:
        ///   <div class="post">
        ///     <h3><a href="/p/38089757/272796/onlyfans">Title</a></h3>
        ///     <div class="post-thumbs"><figure><img src="https://img1.coomerfans.com/storage/…jpg"></figure></div>
        ///     <p>caption</p>
        ///     <span class="post-date">2022-06-12 16:48:45 +0000 UTC</span>
        ///     <a class="view-post" href="/p/38089757/272796/onlyfans">View Post</a>
        ///   </div>
        /// </summary>
        private List<PostResult> ParsePostsFromCreatorHtml(
            string html, string service, string userId, string name, string pageUrl)
        {
            var results = new List<PostResult>();

            string username = string.IsNullOrEmpty(name) ? userId : name;

            // ── Pattern A: /p/{postId}/{userId}/{service} ─────────────────────
            //    (postId is captured up to the next '/', so extra path segments
            //     after it no longer break the match.)
            var postLinks = Regex.Matches(html,
                @"href=""/p/(?<postId>[^""/?#]+)", RegexOptions.IgnoreCase);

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

            // ── Pattern B: /u/{service}/{id}/{name}/{postId} (fallback) ───────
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
                _logger.LogWarning("[CoomerFans] No post links found in creator HTML for {Url}. " +
                    "The page structure may have changed – review the Debug HTML log above.", pageUrl);
                return results;
            }

            foreach (var (postId, block) in postNodes)
            {
                try
                {
                    // Canonical coomerfans post URL: /p/{postId}/{userId}/{service}
                    string postUrl = $"https://{Domain}/p/{postId}/{userId}/{service}";

                    var imgMatch = Regex.Match(block,
                        @"<img[^>]+src=""(?<src>[^""]+)""", RegexOptions.IgnoreCase);
                    string thumbnail = imgMatch.Success
                        ? EnsureAbsolute(imgMatch.Groups["src"].Value)
                        : string.Empty;

                    string title = ExtractTitle(block) ?? $"{username} – Post {postId}";
                    DateTime pubDate = ExtractDate(block);

                    results.Add(new PostResult
                    {
                        Id = postId,
                        Title = WebUtility.HtmlDecode(title),
                        User = userId,
                        Service = service,
                        ThumbnailUrl = thumbnail,
                        FirstVideoUrl = null,   // filled by EnrichPostMediaAsync
                        OriginalUrl = postUrl,
                        AttachmentCount = 1,    // refined by EnrichPostMediaAsync
                        HasVideo = false,       // refined by EnrichPostMediaAsync
                        Published = pubDate
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("[CoomerFans] Failed to parse post block (id={Id}): {Msg}",
                        postId, ex.Message);
                }
            }

            return results;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: Helpers
        // ═════════════════════════════════════════════════════════════════════════

        private static HttpClient BuildHttpClient()
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true
            };

            var client = new HttpClient(handler);
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("text/html"));
            client.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/xhtml+xml"));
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
            if (string.IsNullOrEmpty(url)) return url;
            if (url.StartsWith("http")) return url;
            if (url.StartsWith("//")) return "https:" + url;
            if (url.StartsWith("/")) return $"https://{Domain}{url}";
            return url;
        }

        private static string ExtractBlockAround(string html, int matchIndex, int windowSize)
        {
            // Only a little context before the match (enough for "<h3><a "), so we
            // don't accidentally pull in the preceding "<h2>… posts</h2>" heading.
            int start = Math.Max(0, matchIndex - 60);
            int end = Math.Min(html.Length, matchIndex + windowSize);
            return html[start..end];
        }

        private static string ExtractTitle(string block)
        {
            // Title lives inside the heading's anchor: <h3><a href="/p/…">Title</a></h3>
            var m = Regex.Match(block,
                @"<h[123][^>]*>\s*<a[^>]*>(?<t>[^<]{1,200})</a>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups["t"].Value.Trim();

            m = Regex.Match(block,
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

            // e.g. "2022-06-12 16:48:45 +0000 UTC" – grab the date portion.
            m = Regex.Match(block, @"\b(?<d>\d{4}-\d{2}-\d{2})\b");
            if (m.Success && DateTime.TryParse(m.Groups["d"].Value, out dt))
                return dt;

            return DateTime.Now;
        }

        public string GetDomain() => Domain;
    }
}