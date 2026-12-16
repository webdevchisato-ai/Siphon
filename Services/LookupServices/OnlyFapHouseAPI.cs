// Services/LookupServices/OnlyFapHouseAPI.cs
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Services.LookupServices
{
    /// <summary>
    /// Lookup for onlyfaphouse.com. Same engine as coomerfans.com (profiles /c/{service}/{id}/{name}, posts /post/{postId}/{userId}/{service}/{name}).
    /// Search /?q=, ?page=N, 30 posts a page, and creator pages only link to the next page.
    /// </summary>
    public class OnlyFapHouseAPI
    {
        private readonly ILogger<OnlyFapHouseAPI> _logger;
        private const string Domain = "onlyfaphouse.com";
        private const string ImageDomain = "onlyfaphouse.com";
        private static readonly SemaphoreSlim _requestThrottle = new(1, 1);
        private static readonly ConcurrentDictionary<string, (string html, DateTime cachedAt)> _htmlCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly HttpClient _httpClient = BuildHttpClient();
        private static readonly TimeSpan HtmlCacheLifetime = TimeSpan.FromMinutes(2);

        // Pages walked per crawl call. The caller resumes from CrawlCreatorsAsync's
        // NextUrl when the user browses past the end of the cached list.
        private const int DefaultCrawlPages = 8;

        // The caller advances Offset in steps of 50, so one "page" == 50 posts.
        private const int PostsPageSize = 50;

        // Services onlyfaphouse.com hosts – used when the user gives an id/name but no service.
        private static readonly string[] KnownServices = { "onlyfans", "fansly", "candfans" };

        // Static caches survive across the per-request `new OnlyFapHouseAPI(...)` instances.
        //   _idToName   : "service/id"   -> raw name slug   (for building /u/ URLs)
        //   _nameToId   : "service/name" -> id              (if the user typed a name)
        //   _postMedia  : "service/id/postId" -> resolved media (avoids re-hitting detail pages)
        private static readonly ConcurrentDictionary<string, string> _idToName =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, string> _nameToId =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, (string video, string image, int count)> _postMedia =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, (List<PostResult> posts, DateTime cachedAt)> _postResultCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim _postFetchGate = new(1, 1);
        private static readonly TimeSpan PostResultCacheLifetime = TimeSpan.FromMinutes(5);
        private const int InitialPostLimit = 20;

        /// <summary>
        /// Set by ScrapeCreatorPostsAsync from the creator page's own pagination links.
        /// -1 when unknown. Read straight off the page we already fetched – no crawling.
        /// </summary>
        public int LastKnownPageCount { get; private set; } = -1;

        /// <summary>
        /// True when LastKnownPageCount came from the creator's "Posts: N" total
        /// rather than from the pagination links.
        /// </summary>
        public bool LastPageCountIsExact { get; private set; }

        /// <summary>True for any URL on onlyfaphouse.com (including its img*. file hosts).</summary>
        public static bool IsOnlyFapHouseUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            string host = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ? uri.Host : url.Trim();
            return host.Equals(Domain, StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith("." + Domain, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Creator profile URL in the site's own format.</summary>
        public static string BuildCreatorUrl(string service, string id, string name) =>
            $"https://{Domain}/c/{service}/{id}/{name}";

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

        /// <summary>
        /// One slice of the creator listing plus the bookmark needed to continue.
        /// NextUrl is null when the site has no further pages.
        /// </summary>
        public class CreatorCrawlResult
        {
            public List<CreatorResult> Creators { get; set; } = new();
            public string NextUrl { get; set; }
            public int PagesCrawled { get; set; }
        }

        // ─── Constructor ──────────────────────────────────────────────────────────

        public OnlyFapHouseAPI(ILogger<OnlyFapHouseAPI> logger)
        {
            _logger = logger;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PUBLIC: CrawlCreatorsAsync
        //  onlyfaphouse.com has NO JSON API, so we scrape the listing and follow the site's
        //  OWN pagination links (scheme-agnostic). Walks at most maxPages, then hands
        //  back where it stopped so the caller can resume later instead of indexing
        //  the whole site up front.
        // ═════════════════════════════════════════════════════════════════════════

        public async Task<CreatorCrawlResult> CrawlCreatorsAsync(
            string startUrl = null, int maxPages = DefaultCrawlPages)
        {
            string currentUrl = string.IsNullOrWhiteSpace(startUrl) ? $"https://{Domain}/" : startUrl;

            _logger.LogInformation("[OnlyFapHouse] ── CrawlCreatorsAsync (from {Url}, max {Max} pages) ──",
                currentUrl, maxPages);

            var result = new CreatorCrawlResult();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visitedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (currentUrl != null && result.PagesCrawled < maxPages)
            {
                if (!visitedUrls.Add(currentUrl)) { currentUrl = null; break; } // loop guard

                var res = await GetHtmlAsync(currentUrl);
                if (res.html == null) { currentUrl = null; break; }

                var pageCreators = ParseCreatorsFromHtml(res.html);

                int added = 0;
                foreach (var c in pageCreators)
                {
                    if (seen.Add($"{c.Service}/{c.Id}")) { result.Creators.Add(c); added++; }
                }

                result.PagesCrawled++;

                // Log the first few pages of each batch, then thin it out.
                if (result.PagesCrawled <= 3 || result.PagesCrawled % 20 == 0)
                {
                    _logger.LogInformation(
                        "[OnlyFapHouse] Creators page {Page} ({Url}): {Cards} cards, +{Added} new (batch total {Total}).",
                        result.PagesCrawled, currentUrl, pageCreators.Count, added, result.Creators.Count);
                }

                // Empty page or a page that's pure repeats means the listing is done.
                if (pageCreators.Count == 0 || (added == 0 && result.PagesCrawled > 1))
                {
                    currentUrl = null;
                    break;
                }

                currentUrl = FindNextPageUrl(res.html, currentUrl);
            }

            result.NextUrl = currentUrl;

            _logger.LogInformation(
                "[OnlyFapHouse] Crawl batch finished: {Total} creators across {Pages} pages. More available: {More}",
                result.Creators.Count, result.PagesCrawled, result.NextUrl != null);

            return result;
        }

        /// <summary>
        /// Convenience wrapper for callers that just want a one-shot listing and
        /// don't care about resuming.
        /// </summary>
        public async Task<List<CreatorResult>> FetchCreatorsAsync(int offset = 0)
        {
            var crawl = await CrawlCreatorsAsync(null, DefaultCrawlPages);
            return crawl.Creators;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PUBLIC: SearchCreatorsAsync
        //  The cache only ever holds however far we've crawled, so a text search has
        //  to go out to onlyfaphouse.com itself. The site's search URL isn't documented, so
        //  we try the usual suspects and keep whichever one actually returns creators
        //  whose name/id matches. If the param is ignored we just get the homepage
        //  back, nothing matches, and we move on.
        // ═════════════════════════════════════════════════════════════════════════

        public async Task<List<CreatorResult>> SearchCreatorsAsync(
            string query, string serviceType = null, int maxPages = 5)
        {
            var empty = new List<CreatorResult>();
            if (string.IsNullOrWhiteSpace(query)) return empty;

            string q = query.Trim();
            bool anyService = string.IsNullOrWhiteSpace(serviceType) ||
                              serviceType.Equals("all", StringComparison.OrdinalIgnoreCase);

            // A pasted URL / "id/name" pair isn't a text search – resolve it directly.
            var direct = ParseDirectInput(q, serviceType);
            if (direct.id != null && direct.name != null)
            {
                string svc = direct.service;
                if (string.IsNullOrWhiteSpace(svc) || svc.Equals("all", StringComparison.OrdinalIgnoreCase))
                    svc = await ProbeServiceAsync(direct.id, direct.name, anyService ? null : serviceType);

                if (!string.IsNullOrWhiteSpace(svc))
                {
                    _idToName[$"{svc}/{direct.id}"] = direct.name;
                    _nameToId[$"{svc}/{direct.name}"] = direct.id;

                    _logger.LogInformation("[OnlyFapHouse] Direct creator input resolved: {Svc}/{Id}/{Name}",
                        svc, direct.id, direct.name);

                    return new List<CreatorResult>
                    {
                        new()
                        {
                            Id = direct.id,
                            Name = WebUtility.HtmlDecode(direct.name),
                            Service = svc,
                            ProfileIconUrl = $"https://{ImageDomain}/istorage/{direct.id}.jpg",
                            Updated = DateTime.MinValue,
                            Indexed = DateTime.MinValue,
                            Favorited = 0
                        }
                    };
                }
            }

            string enc = Uri.EscapeDataString(q);
            var templates = new[]
            {
                $"https://{Domain}/?q={enc}",
                $"https://{Domain}/search?q={enc}",
                $"https://{Domain}/?s={enc}",
                $"https://{Domain}/?search={enc}",
                $"https://{Domain}/search/{enc}",
                $"https://{Domain}/?name={enc}"
            };

            foreach (string template in templates)
            {
                var matches = await CollectSearchMatchesAsync(
                    template, q, anyService ? null : serviceType, maxPages);

                if (matches.Count > 0)
                {
                    _logger.LogInformation("[OnlyFapHouse] Site search matched {Count} creator(s) via {Url}",
                        matches.Count, template);
                    return matches;
                }
            }

            _logger.LogWarning("[OnlyFapHouse] Site search found no creator matching '{Query}'.", q);
            return empty;
        }

        private async Task<List<CreatorResult>> CollectSearchMatchesAsync(
            string startUrl, string query, string serviceFilter, int maxPages)
        {
            var matches = new List<CreatorResult>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string current = startUrl;

            for (int page = 0; page < maxPages && current != null; page++)
            {
                if (!visited.Add(current)) break;

                var res = await GetHtmlSimpleAsync(current);
                if (res.html == null || res.status != HttpStatusCode.OK) break;

                var parsed = ParseCreatorsFromHtml(res.html);
                if (parsed.Count == 0) break;

                foreach (var c in parsed)
                {
                    if (!IsQueryMatch(c, query)) continue;

                    if (serviceFilter != null &&
                        !string.Equals(c.Service, serviceFilter, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (seen.Add($"{c.Service}/{c.Id}")) matches.Add(c);
                }

                // If the very first page of this candidate URL produced nothing, the
                // search parameter was almost certainly ignored – don't waste requests
                // walking the whole homepage.
                if (page == 0 && matches.Count == 0) break;

                current = FindNextPageUrl(res.html, current);
            }

            return matches;
        }

        private static bool IsQueryMatch(CreatorResult c, string query)
        {
            if (c == null) return false;

            if (!string.IsNullOrEmpty(c.Id) &&
                c.Id.Equals(query, StringComparison.OrdinalIgnoreCase)) return true;

            if (string.IsNullOrEmpty(c.Name)) return false;

            if (c.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;

            // Fuzzy-ish: ignore separators so "ahri uwu" matches "ahriuwu".
            string a = Normalise(c.Name);
            string b = Normalise(query);
            return a.Length > 0 && b.Length > 0 && a.Contains(b, StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalise(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return new string(s.Where(char.IsLetterOrDigit).ToArray());
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PUBLIC: FetchPostsAsync  (3-arg signature unchanged for the caller)
        //  Resolves the required name slug from direct input / cache / live search,
        //  then scrapes the creator's post listing and enriches each post with real
        //  media info so HasVideo / FirstVideoUrl are accurate.
        // ═════════════════════════════════════════════════════════════════════════

        public async Task<List<PostResult>> FetchPostsAsync(
            string serviceType, string searchUser, int offset, bool enrichMedia = false)
        {
            _logger.LogInformation(
                "[OnlyFapHouse] ── FetchPostsAsync  service={Service} user={User} offset={Offset} ──",
                serviceType, searchUser, offset);

            if (string.IsNullOrWhiteSpace(searchUser))
            {
                _logger.LogWarning("[OnlyFapHouse] No user/id supplied – onlyfaphouse.com has no global post feed.");
                return new List<PostResult>();
            }

            var directKey = ParseDirectInput(searchUser, serviceType);
            string normalizedProfile = directKey.id != null && directKey.service != null
                ? $"{directKey.service.ToLowerInvariant()}/{directKey.id}"
                : $"{serviceType.ToLowerInvariant()}/{searchUser.Trim().ToLowerInvariant()}";
            string cacheKey = $"{normalizedProfile}|{offset}|media:{enrichMedia}";

            if (_postResultCache.TryGetValue(cacheKey, out var cached) &&
                DateTime.UtcNow - cached.cachedAt < PostResultCacheLifetime)
            {
                _logger.LogInformation("[OnlyFapHouse] Returning cached post result for {Key}.", cacheKey);
                return cached.posts.Select(ClonePostResult).ToList();
            }

            await _postFetchGate.WaitAsync();
            try
            {
                // Resolve (service, id, name). serviceType may be "all".
                var resolved = await ResolveCreatorAsync(serviceType, searchUser);

                if (resolved.name == null || resolved.id == null || resolved.service == null)
                {
                    _logger.LogWarning(
                        "[OnlyFapHouse] Could not resolve {Service}/{User}. Paste the full profile URL " +
                        "(https://{Domain}/c/onlyfans/365976/hannahrosse) or use \"id/name\".",
                        serviceType, searchUser, Domain);
                    return new List<PostResult> { new() { Id = "Not Found" } };
                }

                var posts = await ScrapeCreatorPostsAsync(
                    resolved.service, resolved.id, resolved.name, offset, enrichMedia);
                if (posts.Count > 0 && !IsFailurePost(posts[0]))
                    _postResultCache[cacheKey] = (posts.Select(ClonePostResult).ToList(), DateTime.UtcNow);
                return posts;
            }
            finally
            {
                _postFetchGate.Release();
            }
        }

        private static PostResult ClonePostResult(PostResult post)
        {
            return new PostResult
            {
                Id = post.Id,
                Title = post.Title,
                User = post.User,
                Service = post.Service,
                ThumbnailUrl = post.ThumbnailUrl,
                FirstVideoUrl = post.FirstVideoUrl,
                OriginalUrl = post.OriginalUrl,
                AttachmentCount = post.AttachmentCount,
                HasVideo = post.HasVideo,
                Published = post.Published
            };
        }

        private static bool IsFailurePost(PostResult post)
        {
            return post.Id == "Not Found" ||
                   post.Id == "End Of Posts" ||
                   post.Id?.StartsWith("OnlyFapHouse API Error", StringComparison.OrdinalIgnoreCase) == true;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: creator-name resolution
        // ═════════════════════════════════════════════════════════════════════════

        private async Task<(string service, string id, string name)> ResolveCreatorAsync(
            string serviceType, string searchUser)
        {
            bool anyService = string.IsNullOrWhiteSpace(serviceType) ||
                              serviceType.Equals("all", StringComparison.OrdinalIgnoreCase);

            // ── 0. Directly-specified creator ─────────────────────────────────
            //    Full URL, "service/id/name", "id/name" or "name/id".
            var direct = ParseDirectInput(searchUser, serviceType);

            if (direct.id != null && direct.name != null)
            {
                string svc = direct.service;
                if (string.IsNullOrWhiteSpace(svc) || svc.Equals("all", StringComparison.OrdinalIgnoreCase))
                    svc = await ProbeServiceAsync(direct.id, direct.name, anyService ? null : serviceType);

                if (!string.IsNullOrWhiteSpace(svc))
                {
                    _idToName[$"{svc}/{direct.id}"] = direct.name;
                    _nameToId[$"{svc}/{direct.name}"] = direct.id;

                    _logger.LogInformation("[OnlyFapHouse] Resolved directly from input: {Svc}/{Id}/{Name}",
                        svc, direct.id, direct.name);

                    return (svc, direct.id, direct.name);
                }
            }

            // If the user pasted a /p/ post URL we at least got service + id.
            string lookupKey = direct.id ?? searchUser;
            string lookupService = (direct.service != null && !direct.service.Equals("all", StringComparison.OrdinalIgnoreCase))
                ? direct.service
                : serviceType;

            bool lookupAnyService = string.IsNullOrWhiteSpace(lookupService) ||
                                    lookupService.Equals("all", StringComparison.OrdinalIgnoreCase);

            // ── 1. In-memory static cache (populated while browsing Artists) ───
            if (!lookupAnyService)
            {
                if (_idToName.TryGetValue($"{lookupService}/{lookupKey}", out var nameById))
                    return (lookupService, lookupKey, nameById);

                if (_nameToId.TryGetValue($"{lookupService}/{lookupKey}", out var idByName))
                    return (lookupService, idByName, lookupKey);
            }
            else
            {
                foreach (var kvp in _idToName)
                {
                    var parts = kvp.Key.Split('/', 2);
                    if (parts.Length == 2 && parts[1].Equals(lookupKey, StringComparison.OrdinalIgnoreCase))
                        return (parts[0], lookupKey, kvp.Value);
                }
                foreach (var kvp in _nameToId)
                {
                    var parts = kvp.Key.Split('/', 2);
                    if (parts.Length == 2 && parts[1].Equals(lookupKey, StringComparison.OrdinalIgnoreCase))
                        return (parts[0], kvp.Value, parts[1]);
                }
            }

            // ── 2. On-disk creators cache written by ExternalIntegrationsModel ─
            var fromDisk = await ResolveFromDiskCacheAsync(lookupService, lookupKey, lookupAnyService);
            if (fromDisk.name != null) return fromDisk;

            // ── 3. Live site search (the cache only holds what we've crawled) ──
            _logger.LogInformation("[OnlyFapHouse] '{User}' not cached – falling back to live site search.", lookupKey);

            var hits = await SearchCreatorsAsync(lookupKey, lookupAnyService ? null : lookupService);

            var best = hits.FirstOrDefault(h =>
                           (h.Id != null && h.Id.Equals(lookupKey, StringComparison.OrdinalIgnoreCase)) ||
                           (h.Name != null && h.Name.Equals(lookupKey, StringComparison.OrdinalIgnoreCase)))
                       ?? hits.FirstOrDefault();

            if (best != null)
            {
                // ParseCreatorsFromHtml stored the RAW slug – we need that for the URL,
                // not the HTML-decoded display name.
                string rawName = _idToName.TryGetValue($"{best.Service}/{best.Id}", out var slug)
                    ? slug
                    : best.Name;

                _logger.LogInformation("[OnlyFapHouse] Live search resolved {Svc}/{Id}/{Name}",
                    best.Service, best.Id, rawName);

                return (best.Service, best.Id, rawName);
            }

            return (lookupService, lookupKey, null);
        }

        /// <summary>
        /// Accepts a full profile URL, a post URL, "service/id/name", "id/name" or
        /// "name/id" and pulls the pieces apart. Returns nulls for anything it can't
        /// determine.
        /// </summary>
        private static (string service, string id, string name) ParseDirectInput(
            string input, string serviceType)
        {
            if (string.IsNullOrWhiteSpace(input)) return (null, null, null);

            string s = input.Trim();

            // https://onlyfaphouse.com/c/{service}/{id}/{name}
            var profile = Regex.Match(s,
                @"/c/(?<service>[^/\s]+)/(?<id>[^/\s]+)/(?<name>[^/\s?#]+)", RegexOptions.IgnoreCase);
            if (profile.Success)
                return (profile.Groups["service"].Value,
                        profile.Groups["id"].Value,
                        profile.Groups["name"].Value);

            // https://onlyfaphouse.com/post/{postId}/{userId}/{service}/{name}
            var post = Regex.Match(s,
                @"/post/[^/\s]+/(?<id>[^/\s]+)/(?<service>[^/\s?#]+)(?:/(?<name>[^/\s?#]+))?", RegexOptions.IgnoreCase);
            if (post.Success)
                return (post.Groups["service"].Value,
                        post.Groups["id"].Value,
                        post.Groups["name"].Success ? post.Groups["name"].Value : null);

            // Anything else with a scheme is a URL we don't understand.
            if (s.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return (null, null, null);

            string preferred = (string.IsNullOrWhiteSpace(serviceType) ||
                                serviceType.Equals("all", StringComparison.OrdinalIgnoreCase))
                ? null
                : serviceType;

            var parts = s.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length >= 3 && !parts[0].All(char.IsDigit))
                return (parts[0], parts[1], parts[2]);

            if (parts.Length >= 2)
            {
                bool firstIsId = parts[0].All(char.IsDigit);
                bool secondIsId = parts[1].All(char.IsDigit);

                if (firstIsId && !secondIsId) return (preferred, parts[0], parts[1]);
                if (secondIsId && !firstIsId) return (preferred, parts[1], parts[0]);

                return (preferred, parts[0], parts[1]); // assume id/name ordering
            }

            return (null, null, null);
        }

        /// <summary>
        /// When the user gives an id/name but leaves Service on "Global Search", try
        /// each known service until a profile URL comes back 200.
        /// </summary>
        private async Task<string> ProbeServiceAsync(string id, string name, string preferred)
        {
            var order = new List<string>();

            if (!string.IsNullOrWhiteSpace(preferred) &&
                !preferred.Equals("all", StringComparison.OrdinalIgnoreCase))
                order.Add(preferred);

            foreach (var svc in KnownServices)
                if (!order.Contains(svc, StringComparer.OrdinalIgnoreCase)) order.Add(svc);

            foreach (string svc in order)
            {
                string url = $"https://{Domain}/c/{svc}/{id}/{name}";
                var res = await GetHtmlSimpleAsync(url);

                if (res.status == HttpStatusCode.OK && res.html != null && !LooksLikeNotFound(res.html))
                {
                    _logger.LogInformation("[OnlyFapHouse] Probe hit: {Url}", url);
                    return svc;
                }

                _logger.LogInformation("[OnlyFapHouse] Probe miss ({Status}): {Url}", (int)res.status, url);
            }

            return null;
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
                _logger.LogWarning("[OnlyFapHouse] Disk creator-cache lookup failed: {Msg}", ex.Message);
            }

            return (serviceType, searchUser, null);
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: scrape a creator's posts
        //  Jumps straight to the requested page instead of walking every page in
        //  between, and records the creator's total page count for the UI selector.
        // ═════════════════════════════════════════════════════════════════════════

        private async Task<List<PostResult>> ScrapeCreatorPostsAsync(
            string service, string id, string name, int offset, bool enrichMedia)
        {
            int targetPageIndex = Math.Max(0, offset / PostsPageSize);
            string baseUrl = $"https://{Domain}/c/{service}/{id}/{name}";

            _logger.LogInformation("[OnlyFapHouse] Scraping posts for {Service}/{Id}/{Name} (target page {Page}).",
                service, id, name, targetPageIndex + 1);

            var first = await GetHtmlAsync(baseUrl);

            if (first.status == HttpStatusCode.NotFound || first.html == null || LooksLikeNotFound(first.html))
            {
                _logger.LogWarning("[OnlyFapHouse] Creator page returned Not Found ({Url}).", baseUrl);
                return new List<PostResult> { new() { Id = "Not Found" } };
            }

            var pagination = AnalysePagination(first.html);

            // Creator pages only link to the NEXT page, so the link scan alone would
            // always say "2 pages". Prefer the "Posts: N" total when the page shows
            // one; otherwise report the count as unknown.
            int totalPosts = ExtractTotalPostCount(first.html);
            int firstPageSize = CountPostLinks(first.html);
            bool nextLinkOnly = Regex.IsMatch(first.html, @"<a[^>]+class=""next""", RegexOptions.IgnoreCase) &&
                                pagination.pageCount == 2;

            if (totalPosts >= 0 && firstPageSize > 0)
            {
                int pages = Math.Max(1, (int)Math.Ceiling(totalPosts / (double)firstPageSize));
                pagination = (pagination.scheme ?? "page", pagination.scheme == null ? 1 : pagination.step, pages, pages);
                LastPageCountIsExact = true;
            }
            else if (nextLinkOnly)
            {
                pagination = (pagination.scheme, pagination.step, pagination.max, -1);
            }

            LastKnownPageCount = pagination.pageCount;

            _logger.LogInformation("[OnlyFapHouse] Pagination: scheme={Scheme} step={Step} pages={Pages}",
                pagination.scheme ?? "none", pagination.step, pagination.pageCount);

            string html = first.html;
            string finalUrl = baseUrl;

            if (targetPageIndex > 0)
            {
                if (pagination.pageCount > 0 && targetPageIndex + 1 > pagination.pageCount)
                {
                    _logger.LogInformation("[OnlyFapHouse] Requested page {Page} is past the last page ({Last}).",
                        targetPageIndex + 1, pagination.pageCount);
                    return new List<PostResult> { new() { Id = "End Of Posts" } };
                }

                string jumpUrl = BuildPageUrl(baseUrl, pagination, targetPageIndex);

                if (jumpUrl != null)
                {
                    var res = await GetHtmlAsync(jumpUrl);

                    if (res.html == null || res.status == HttpStatusCode.NotFound || LooksLikeNotFound(res.html))
                        return new List<PostResult> { new() { Id = "End Of Posts" } };

                    // Some sites clamp out-of-range pages back to page 1.
                    if (string.Equals(res.html, first.html, StringComparison.Ordinal))
                    {
                        _logger.LogInformation("[OnlyFapHouse] Page {Page} returned identical content to page 1 – treating as end.",
                            targetPageIndex + 1);
                        return new List<PostResult> { new() { Id = "End Of Posts" } };
                    }

                    html = res.html;
                    finalUrl = jumpUrl;
                }
                else
                {
                    // No usable pagination scheme – fall back to walking link by link.
                    string url = baseUrl;
                    var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { baseUrl };

                    for (int page = 0; page < targetPageIndex; page++)
                    {
                        string next = FindNextPageUrl(html, url);
                        if (next == null || !visited.Add(next))
                            return new List<PostResult> { new() { Id = "End Of Posts" } };

                        var res = await GetHtmlAsync(next);
                        if (res.html == null || res.status == HttpStatusCode.NotFound)
                            return new List<PostResult> { new() { Id = "End Of Posts" } };

                        html = res.html;
                        url = next;
                    }

                    finalUrl = url;
                }
            }

            var posts = ParsePostsFromCreatorHtml(html, service, id, name, finalUrl);

            if (posts.Count == 0)
            {
                return offset == 0
                    ? new List<PostResult> { new() { Id = "Not Found" } }
                    : new List<PostResult> { new() { Id = "End Of Posts" } };
            }

            posts = posts.Take(InitialPostLimit).ToList();

            if (enrichMedia)
                await EnrichPostMediaAsync(posts, service, id);

            return posts.OrderByDescending(x => x.Published).ToList();
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: per-post media enrichment (visits /post/{postId}/{userId}/{service}/{name})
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
                    string detailUrl = !string.IsNullOrEmpty(post.OriginalUrl)
                        ? post.OriginalUrl
                        : $"https://{Domain}/post/{post.Id}/{userId}/{service}";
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
                    _logger.LogWarning("[OnlyFapHouse] Media enrich failed for post {Id}: {Msg}", post.Id, ex.Message);
                }
                finally
                {
                    sem.Release();
                }
            });

            await Task.WhenAll(tasks);

            _logger.LogInformation("[OnlyFapHouse] Enriched {Count} posts ({Videos} with video).",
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
            if (TryGetCachedHtml(url, out string cachedHtml))
                return (cachedHtml, HttpStatusCode.OK);

            // ── Fast path: plain HttpClient ───────────────────────────────────
            try
            {
                await _requestThrottle.WaitAsync();
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500));
                    using var resp = await _httpClient.GetAsync(url);
                    string body = await resp.Content.ReadAsStringAsync();

                    _logger.LogInformation("[OnlyFapHouse] HttpClient {Status} | {Url} | len={Len}",
                        (int)resp.StatusCode, url, body.Length);

                    if (resp.StatusCode == HttpStatusCode.NotFound)
                        return (body, HttpStatusCode.NotFound);

                    // Server-rendered pages come back complete – trust anything reasonably sized.
                    if (resp.StatusCode == HttpStatusCode.OK && body.Length > 500)
                    {
                        _htmlCache[url] = (body, DateTime.UtcNow);
                        return (body, HttpStatusCode.OK);
                    }

                    if (resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                    {
                        string preview = body.Length > 500 ? body[..500] : body;
                        preview = Regex.Replace(preview, @"\s+", " ").Trim();
                        _logger.LogWarning(
                            "[OnlyFapHouse] 503 details | Url={Url} | RetryAfter={RetryAfter} | Server={Server} | Body={Body}",
                            url,
                            resp.Headers.RetryAfter?.ToString() ?? "none",
                            resp.Headers.TryGetValues("Server", out var servers) ? string.Join(",", servers) : "none",
                            preview);
                    }

                    _logger.LogWarning("[OnlyFapHouse] HttpClient body too small/odd – trying browser for {Url}.", url);
                }
                finally
                {
                    _requestThrottle.Release();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[OnlyFapHouse] HttpClient error for {Url}: {Msg}. Trying browser.", url, ex.Message);
            }

            // ── Fallback: headless browser (handles any JS-rendered page) ──────
            try
            {
                var result = await WithBrowserAsync(browser => NavigateAsync(browser, url));
                _logger.LogInformation("[OnlyFapHouse] Browser {Status} | {Url} | len={Len}",
                    (int)result.status, url, result.html?.Length ?? 0);
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[OnlyFapHouse] Browser fetch failed for {Url}: {Msg}", url, ex.Message);
                return (null, HttpStatusCode.InternalServerError);
            }
        }

        /// <summary>
        /// HttpClient-only fetch. Used for cheap probes and search-URL discovery where
        /// spinning up Chromium for a 404 would be absurd.
        /// </summary>
        private async Task<(string html, HttpStatusCode status)> GetHtmlSimpleAsync(string url)
        {
            if (TryGetCachedHtml(url, out string cachedHtml))
                return (cachedHtml, HttpStatusCode.OK);

            try
            {
                await _requestThrottle.WaitAsync();
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500));
                    using var resp = await _httpClient.GetAsync(url);
                    string body = await resp.Content.ReadAsStringAsync();
                    if (resp.StatusCode == HttpStatusCode.OK)
                        _htmlCache[url] = (body, DateTime.UtcNow);
                    return (body, resp.StatusCode);
                }
                finally
                {
                    _requestThrottle.Release();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[OnlyFapHouse] Simple fetch failed for {Url}: {Msg}", url, ex.Message);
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

            await Task.Delay(TimeSpan.FromSeconds(7));
            string html = await page.GetContentAsync();

            if (IsBrowserChallenge(html))
            {
                await Task.Delay(TimeSpan.FromSeconds(8));
                html = await page.GetContentAsync();
            }

            if (IsBrowserChallenge(html))
                return (html, HttpStatusCode.ServiceUnavailable);

            return (html, HttpStatusCode.OK);
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: pagination
        // ═════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Works out which pagination scheme the page uses (?o= offsets vs ?page=
        /// numbers), the step between pages, and the highest page number linked.
        /// </summary>
        private static (string scheme, int step, int max, int pageCount) AnalysePagination(string html)
        {
            var buckets = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in Regex.Matches(html,
                @"href=""[^""]*[?&](?<p>o|page)=(?<v>\d+)", RegexOptions.IgnoreCase))
            {
                string p = m.Groups["p"].Value.ToLowerInvariant();
                if (!int.TryParse(m.Groups["v"].Value, out int v)) continue;

                if (!buckets.TryGetValue(p, out var list))
                {
                    list = new List<int>();
                    buckets[p] = list;
                }
                list.Add(v);
            }

            if (buckets.Count == 0) return (null, 0, 0, -1);

            var best = buckets.OrderByDescending(b => b.Value.Count).First();
            string scheme = best.Key;

            var positives = best.Value.Where(v => v > 0).ToList();
            int step = scheme == "page" ? 1 : (positives.Count > 0 ? positives.Min() : PostsPageSize);
            if (step <= 0) step = scheme == "page" ? 1 : PostsPageSize;

            int max = best.Value.Count > 0 ? best.Value.Max() : 0;

            int pageCount = -1;
            if (max > 0)
                pageCount = scheme == "page" ? max : (max / step) + 1;

            return (scheme, step, max, pageCount);
        }

        private static string BuildPageUrl(
            string baseUrl, (string scheme, int step, int max, int pageCount) pagination, int targetPageIndex)
        {
            if (pagination.scheme == null) return null;

            int value = pagination.scheme == "page"
                ? targetPageIndex + 1
                : targetPageIndex * pagination.step;

            string sep = baseUrl.Contains('?') ? "&" : "?";
            return $"{baseUrl}{sep}{pagination.scheme}={value}";
        }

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
        /// /c/{service}/{id}/{name} href so the name slug is remembered for later
        /// post lookups.
        /// </summary>
        private List<CreatorResult> ParseCreatorsFromHtml(string html)
        {
            var results = new List<CreatorResult>();

            var thumbMatches = Regex.Matches(html,
                @"<div[^>]+class=""thumb""[^>]*>(.*?)</div>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);

            foreach (Match m in thumbMatches)
            {
                try
                {
                    string block = m.Groups[1].Value;

                    // href="/c/{service}/{id}/{name}"
                    var hrefMatch = Regex.Match(block,
                        @"href=""/c/(?<service>[^/]+)/(?<id>[^/]+)/(?<name>[^""]+)""",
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
                    _logger.LogWarning("[OnlyFapHouse] Failed to parse creator thumb block: {Msg}", ex.Message);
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
        ///     <h3><a href="/post/81651078/361045/onlyfans/aegyoyo">Title</a></h3>
        ///     <div class="post-thumbs"><figure><img src="https://img6.onlyfaphouse.com/storage/…jpg"></figure></div>
        ///     <p>caption</p>
        ///     <span class="post-date">2022-06-12 16:48:45 +0000 UTC</span>
        ///     <a class="view-post" href="/post/81651078/361045/onlyfans/aegyoyo">View Post</a>
        ///   </div>
        /// </summary>
        private List<PostResult> ParsePostsFromCreatorHtml(
            string html, string service, string userId, string name, string pageUrl)
        {
            var results = new List<PostResult>();

            string username = string.IsNullOrEmpty(name) ? userId : name;

            // ── Pattern A: /post/{postId}/{userId}/{service}/{name} ───────────
            //    (postId is captured up to the next '/', so extra path segments
            //     after it no longer break the match.)
            var postLinks = Regex.Matches(html,
                @"href=""/post/(?<postId>[^""/?#]+)", RegexOptions.IgnoreCase);

            _logger.LogInformation("[OnlyFapHouse] Post HTML Pattern A (/post/) found {Count} links.",
                postLinks.Count);

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var postNodes = new List<(string postId, string blockHtml)>();

            foreach (Match m in postLinks)
            {
                string pid = m.Groups["postId"].Value;
                if (seenIds.Add(pid))
                    postNodes.Add((pid, ExtractBlockAround(html, m.Index, 2000)));
            }

            // ── Pattern B: /c/{service}/{id}/{name}/{postId} (fallback) ───────
            if (postNodes.Count == 0)
            {
                var patternB = Regex.Matches(html,
                    @"href=""/c/[^/]+/[^/]+/[^/]+/(?<postId>[^""?#/]+)""",
                    RegexOptions.IgnoreCase);

                _logger.LogInformation("[OnlyFapHouse] Post HTML Pattern B (/c/…) found {Count} links.",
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
                _logger.LogWarning("[OnlyFapHouse] No post links found in creator HTML for {Url}. " +
                    "The page structure may have changed – review the Debug HTML log above.", pageUrl);
                return results;
            }

            foreach (var (postId, block) in postNodes)
            {
                try
                {
                    // Canonical post URL: /post/{postId}/{userId}/{service}/{name}
                    string postUrl = $"https://{Domain}/post/{postId}/{userId}/{service}/{name}";

                    var imgMatch = Regex.Match(block,
                        @"<img[^>]+src=""(?<src>[^""]+)""", RegexOptions.IgnoreCase);
                    string thumbnail = imgMatch.Success
                        ? EnsureAbsolute(imgMatch.Groups["src"].Value)
                        : string.Empty;

                    string firstVideo = null;
                    int attachmentCount = 0;
                    foreach (Match mediaMatch in Regex.Matches(block,
                        @"(?:href|src)=""(?<url>[^""]+)""", RegexOptions.IgnoreCase))
                    {
                        string mediaUrl = EnsureAbsolute(WebUtility.HtmlDecode(mediaMatch.Groups["url"].Value));
                        if (IsVideo(mediaUrl))
                        {
                            firstVideo ??= mediaUrl;
                            attachmentCount++;
                        }
                        else if (IsImage(mediaUrl) && !mediaUrl.Contains("/istorage/", StringComparison.OrdinalIgnoreCase))
                        {
                            attachmentCount++;
                        }
                    }

                    if (string.IsNullOrEmpty(thumbnail) && !string.IsNullOrEmpty(firstVideo))
                        thumbnail = firstVideo;

                    string title = ExtractTitle(block) ?? $"{username} – Post {postId}";
                    DateTime pubDate = ExtractDate(block);

                    results.Add(new PostResult
                    {
                        Id = postId,
                        Title = WebUtility.HtmlDecode(title),
                        User = userId,
                        Service = service,
                        ThumbnailUrl = thumbnail,
                        FirstVideoUrl = firstVideo,
                        OriginalUrl = postUrl,
                        AttachmentCount = Math.Max(1, attachmentCount),
                        HasVideo = !string.IsNullOrEmpty(firstVideo),
                        Published = pubDate
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("[OnlyFapHouse] Failed to parse post block (id={Id}): {Msg}",
                        postId, ex.Message);
                }
            }

            return results;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: Helpers
        // ═════════════════════════════════════════════════════════════════════════

        private static bool IsBrowserChallenge(string html)
        {
            if (string.IsNullOrWhiteSpace(html)) return false;
            return html.Contains("Checking your browser", StringComparison.OrdinalIgnoreCase) ||
                   html.Contains("cf-chl", StringComparison.OrdinalIgnoreCase) ||
                   html.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryGetCachedHtml(string url, out string html)
        {
            if (_htmlCache.TryGetValue(url, out var cached))
            {
                if (DateTime.UtcNow - cached.cachedAt < HtmlCacheLifetime)
                {
                    html = cached.html;
                    return true;
                }
                _htmlCache.TryRemove(url, out _);
            }
            html = null;
            return false;
        }

        private static bool LooksLikeNotFound(string html)
        {
            if (string.IsNullOrEmpty(html)) return true;
            if (html.Length > 1500) return false;
            return Regex.IsMatch(html, @"not\s*found|\b404\b", RegexOptions.IgnoreCase);
        }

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

        /// <summary>"Posts: 132" in the creator page header. -1 when absent.</summary>
        private static int ExtractTotalPostCount(string html)
        {
            var m = Regex.Match(html ?? string.Empty, @">\s*Posts:\s*(?<n>\d+)\s*<", RegexOptions.IgnoreCase);
            return m.Success && int.TryParse(m.Groups["n"].Value, out int n) ? n : -1;
        }

        /// <summary>Distinct post ids linked from a creator page.</summary>
        private static int CountPostLinks(string html)
        {
            if (string.IsNullOrEmpty(html)) return 0;
            return Regex.Matches(html, @"href=""/post/(?<id>[^""/?#]+)", RegexOptions.IgnoreCase)
                .Select(m => m.Groups["id"].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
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
            // Title lives inside the heading's anchor: <h3><a href="/post/…">Title</a></h3>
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