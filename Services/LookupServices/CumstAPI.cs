// Services/LookupServices/CumstAPI.cs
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
    /// cum.st ("OnlyHaven"). Coomer-like archive of OnlyFans / Fansly / Patreon, but with its
    /// own documented JSON API (https://cum.st/api-docs -> /swagger/openapi.yaml):
    ///
    ///   GET /api/v1/posts?o=&n=&q=&service=&type=videos&min_duration=&max_duration=
    ///   GET /api/v1/{service}/user/{id}/posts?o=&n=&q=&type=videos&min_duration=&max_duration=
    ///   GET /api/v1/{service}/user/{id}/profile
    ///   GET /api/v1/{service}/user/{id}/post/{postId}
    ///   GET /api/v1/creators?o=&n=&q=&service=&sort=&content=imported
    ///
    /// Every feed answers { total, posts|creators }, so page counts are exact. Unlike Coomer
    /// it can filter videos (and video length) on the server, which this class uses.
    ///
    /// Files:  https://cdn.cum.st/media/{storageKey}/{variant}   (variant e.g. original.mp4)
    /// Thumbs: https://img.cum.st/thumbnail/{sha256}/preview.webp
    /// Avatar: https://img.cum.st/creator/{service}/{id}/avatar.webp
    ///
    /// The site sits behind DDoS-Guard. Plain requests are tried first; if DDoS-Guard answers
    /// with a challenge instead of JSON, a headless browser opens the home page once to pick up
    /// its cookies, and the request is retried with them.
    ///
    /// The API docs ask clients not to crawl the whole catalogue, so the artist list is crawled
    /// a few pages at a time (the page model extends it as you page through), never all at once.
    /// </summary>
    public class CumstAPI
    {
        private readonly ILogger _logger;
        private readonly string _proxyUrl;

        public const string Domain = "cum.st";
        public const string ApiBase = "https://cum.st/api/v1";
        public const string ImageDomain = "img.cum.st";
        public const string CdnDomain = "cdn.cum.st";
        public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        /// <summary>Services cum.st archives (matches the API's Service enum).</summary>
        public static readonly string[] Services = { "onlyfans", "fansly", "patreon" };

        // The caller advances Offset in steps of 50, so one "page" == 50 posts (also the API max).
        private const int PageSize = 50;

        /// <summary>Artist pages fetched on the first crawl (50 creators each).</summary>
        public const int CreatorCrawlPages = 10;

        // Small pause between consecutive creator pages, to stay polite.
        private static readonly TimeSpan CrawlPageDelay = TimeSpan.FromMilliseconds(300);

        // One HttpClient + cookie jar per route ("direct" or a proxy URL), shared across requests.
        private static readonly ConcurrentDictionary<string, (HttpClient Client, CookieContainer Jar)> _clients = new();
        private static readonly SemaphoreSlim _primeLock = new SemaphoreSlim(1, 1);
        private static readonly ConcurrentDictionary<string, DateTime> _lastPrimed = new();

        // Thumbnails load in bursts of 50; keep a lid on parallel requests.
        private static readonly SemaphoreSlim _imageGate = new SemaphoreSlim(6);

        /// <summary>
        /// Total page count for the lookup that just ran, or -1 when unknown.
        /// Read by ExternalIntegrationsModel to build the page selector.
        /// </summary>
        public int LastKnownPageCount { get; private set; } = -1;

        /// <summary>
        /// True when LastKnownPageCount came from a counted total, false when the API said the
        /// total is approximate.
        /// </summary>
        public bool LastPageCountIsExact { get; private set; } = false;

        /// <param name="proxyUrl">null = direct (lookups). The downloader passes the main relay.</param>
        public CumstAPI(ILogger logger, string proxyUrl = null)
        {
            _logger = logger;
            _proxyUrl = string.IsNullOrWhiteSpace(proxyUrl) ? null : proxyUrl;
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

        // ------------------------------------------------------------------
        // Posts
        // ------------------------------------------------------------------

        /// <param name="serviceType">onlyfans / fansly / patreon, or "all" for the global feed.</param>
        /// <param name="searchUser">Creator id, username or cum.st creator URL; free text when serviceType is "all".</param>
        /// <param name="onlyVideos">Ask the server for video posts only.</param>
        /// <param name="minDurationSec">Server-side minimum video length (implies videos only).</param>
        /// <param name="maxDurationSec">Server-side maximum video length (implies videos only).</param>
        public async Task<List<PostResult>> FetchPostsAsync(
            string serviceType, string searchUser, int offset,
            bool onlyVideos = false, int? minDurationSec = null, int? maxDurationSec = null,
            CancellationToken ct = default)
        {
            LastKnownPageCount = -1;
            LastPageCountIsExact = false;

            try
            {
                string service = string.IsNullOrWhiteSpace(serviceType) ? "all" : serviceType.Trim().ToLowerInvariant();
                string user = searchUser?.Trim() ?? "";

                // A pasted creator link wins over the dropdown.
                if (TryParseCreatorUrl(user, out string urlService, out string urlId, out _))
                {
                    service = urlService;
                    user = urlId;
                }

                bool isUserFeed = !string.IsNullOrWhiteSpace(user) && service != "all";

                if (isUserFeed && !Services.Contains(service))
                {
                    return Sentinel($"Cum.st Error: cum.st only archives OnlyFans, Fansly and Patreon (got \"{service}\").");
                }

                // The API returns an empty page for 1-2 character searches.
                if (!isUserFeed && user.Length > 0 && user.Length < 3)
                {
                    return Sentinel("Cum.st Error: search text needs at least 3 characters.");
                }

                string filters = BuildPostFilters(onlyVideos, minDurationSec, maxDurationSec);
                string apiUrl = isUserFeed
                    ? $"{ApiBase}/{service}/user/{Uri.EscapeDataString(user)}/posts?o={offset}&n={PageSize}{filters}"
                    : $"{ApiBase}/posts?o={offset}&n={PageSize}{filters}" +
                      (user.Length > 0 ? $"&q={Uri.EscapeDataString(user)}" : "");

                _logger.LogInformation($"Fetching cum.st API: {apiUrl}");
                var resp = await GetAsync(apiUrl, ct);

                // Typed a username instead of the numeric id? Look it up and try again.
                if (isUserFeed && resp.Status == HttpStatusCode.NotFound)
                {
                    string resolvedId = await ResolveCreatorIdAsync(service, user, ct);
                    if (!string.IsNullOrEmpty(resolvedId) && resolvedId != user)
                    {
                        _logger.LogInformation($"[cum.st] Resolved \"{user}\" to creator id {resolvedId}.");
                        user = resolvedId;
                        apiUrl = $"{ApiBase}/{service}/user/{Uri.EscapeDataString(user)}/posts?o={offset}&n={PageSize}{filters}";
                        resp = await GetAsync(apiUrl, ct);
                    }
                }

                if (resp.Status == HttpStatusCode.NotFound)
                {
                    return Sentinel("Not Found");
                }

                if (!resp.IsJson || (int)resp.Status >= 400)
                {
                    _logger.LogError($"cum.st API request failed: {(int)resp.Status}. Response: {Truncate(resp.Body, 300)}");
                    return Sentinel(resp.IsJson
                        ? $"Cum.st Error: {ReadError(resp.Body) ?? $"HTTP {(int)resp.Status}"}"
                        : $"Cum.st Error: the site answered HTTP {(int)resp.Status} without data (DDoS-Guard check or outage). Try again later.");
                }

                var root = JsonNode.Parse(resp.Body);
                int total = (int?)root?["total"] ?? 0;
                bool approximate = (bool?)root?["approximate"] ?? false;
                var postsArray = root?["posts"] as JsonArray;

                if (total > 0)
                {
                    LastKnownPageCount = (int)Math.Ceiling(total / (double)PageSize);
                    LastPageCountIsExact = !approximate;
                }

                if (postsArray == null || postsArray.Count == 0)
                {
                    // Past the last page, or nothing matched at all.
                    return Sentinel(offset > 0 || total > 0 ? "End Of Posts" : "No Results");
                }

                return ParsePosts(postsArray, service, isUserFeed ? user : null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError($"cum.st fetch error: {ex.Message}");
                return Sentinel($"Cum.st Error: {ex.Message}");
            }
        }

        /// <summary>Full post detail (attachments with variants). Null when the post doesn't exist.</summary>
        public async Task<JsonNode> FetchPostDetailAsync(string service, string creatorId, string postId, CancellationToken ct = default)
        {
            string apiUrl = $"{ApiBase}/{service}/user/{Uri.EscapeDataString(creatorId)}/post/{Uri.EscapeDataString(postId)}";
            _logger.LogInformation($"Fetching cum.st post: {apiUrl}");

            var resp = await GetAsync(apiUrl, ct);
            if (resp.Status == HttpStatusCode.NotFound) return null;

            if (!resp.IsJson || (int)resp.Status >= 400)
                throw new Exception($"cum.st API answered HTTP {(int)resp.Status}: {Truncate(ReadError(resp.Body) ?? resp.Body, 200)}");

            return JsonNode.Parse(resp.Body);
        }

        private static string BuildPostFilters(bool onlyVideos, int? minDurationSec, int? maxDurationSec)
        {
            string filters = "";
            if (onlyVideos) filters += "&type=videos";
            if (minDurationSec.HasValue && minDurationSec.Value > 0) filters += $"&min_duration={minDurationSec.Value}";
            if (maxDurationSec.HasValue && maxDurationSec.Value > 0) filters += $"&max_duration={maxDurationSec.Value}";
            return filters;
        }

        private List<PostResult> ParsePosts(JsonArray postsArray, string serviceType, string feedUserId)
        {
            var results = new List<PostResult>();

            foreach (var node in postsArray)
            {
                try
                {
                    string postId = node?["id"]?.ToString();
                    if (string.IsNullOrEmpty(postId)) continue;

                    string service = node["service"]?.ToString() ?? serviceType;
                    string creatorId = node["creatorId"]?.ToString() ?? feedUserId;
                    string creatorName = node["creatorName"]?.ToString();

                    string title = node["title"]?.ToString();
                    if (string.IsNullOrWhiteSpace(title)) title = node["captionText"]?.ToString();
                    if (string.IsNullOrWhiteSpace(title)) title = "Untitled";
                    title = Regex.Replace(title, @"\s+", " ").Trim();
                    if (title.Length > 150) title = title.Substring(0, 150) + "...";

                    var post = new PostResult
                    {
                        Id = postId,
                        Title = title,
                        User = !string.IsNullOrWhiteSpace(creatorName) ? creatorName : creatorId,
                        Service = service,
                        Published = FromUnix(node["published"]),
                        OriginalUrl = $"https://{Domain}/creators/{service}/{creatorId}/post/{postId}"
                    };

                    var atts = (node["attachments"] as JsonArray)?
                        .Where(a => a != null)
                        .OrderBy(a => (int?)a["position"] ?? 0)
                        .ToList() ?? new List<JsonNode>();

                    post.AttachmentCount = atts.Count;

                    JsonNode firstVideo = atts.FirstOrDefault(a => a["kind"]?.ToString() == "video");
                    JsonNode firstImage = atts.FirstOrDefault(a => a["kind"]?.ToString() is "image" or "gif");

                    if (firstVideo != null)
                    {
                        post.HasVideo = true;
                        post.FirstVideoUrl = BuildMediaUrl(firstVideo);
                        double? ms = (double?)firstVideo["durationMs"];
                        post.VideoDuration = ms.HasValue ? Math.Round(ms.Value / 1000.0, 1) : 0;
                    }

                    string thumb = null;
                    if (firstVideo != null && ((bool?)firstVideo["hasPreview"] ?? false))
                        thumb = ThumbnailUrl(firstVideo["sha256"]?.ToString());
                    if (thumb == null && firstImage != null)
                        thumb = ThumbnailUrl(firstImage["sha256"]?.ToString());

                    // No still to show – the page grabs a frame from the video instead.
                    post.ThumbnailUrl = thumb ?? post.FirstVideoUrl;

                    results.Add(post);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Failed to parse cum.st post: {ex.Message}");
                }
            }

            return results;
        }

        // ------------------------------------------------------------------
        // Creators
        // ------------------------------------------------------------------

        public static string CreatorsUrl(int offset) =>
            $"{ApiBase}/creators?o={offset}&n={PageSize}&sort=bookmarked&content=imported";

        /// <summary>
        /// Crawls the creator directory (most bookmarked first, creators with content only),
        /// <paramref name="maxPages"/> pages at a time. Returns the URL to resume from, or null
        /// when the end was reached.
        /// </summary>
        public async Task<(List<CreatorResult> Creators, string NextUrl, int PagesCrawled)> CrawlCreatorsAsync(
            string startUrl = null, int maxPages = CreatorCrawlPages, CancellationToken ct = default)
        {
            var creators = new List<CreatorResult>();
            int offset = ReadOffset(startUrl);
            int pages = 0;
            string nextUrl = CreatorsUrl(offset);

            try
            {
                while (pages < maxPages && nextUrl != null)
                {
                    ct.ThrowIfCancellationRequested();
                    if (pages > 0) await Task.Delay(CrawlPageDelay, ct);

                    _logger.LogInformation($"Fetching cum.st creators: {nextUrl}");
                    var resp = await GetAsync(nextUrl, ct);

                    if (!resp.IsJson || (int)resp.Status >= 400)
                    {
                        _logger.LogError($"cum.st creators request failed: {(int)resp.Status}. Response: {Truncate(resp.Body, 300)}");
                        break; // keep nextUrl so a later visit can carry on from here
                    }

                    var root = JsonNode.Parse(resp.Body);
                    int total = (int?)root?["total"] ?? 0;
                    var page = ParseCreators(root?["creators"] as JsonArray);

                    creators.AddRange(page);
                    pages++;
                    offset += page.Count;

                    nextUrl = (page.Count < PageSize || offset >= total) ? null : CreatorsUrl(offset);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError($"cum.st creators crawl error: {ex.Message}");
            }

            return (creators, nextUrl, pages);
        }

        /// <summary>
        /// Live name search (username / display name, 3+ characters). Also accepts a creator URL.
        /// </summary>
        public async Task<List<CreatorResult>> SearchCreatorsAsync(string query, string service = null, CancellationToken ct = default)
        {
            try
            {
                query = query?.Trim() ?? "";

                if (TryParseCreatorUrl(query, out string urlService, out string urlId, out _))
                {
                    var profile = await FetchProfileAsync(urlService, urlId, ct);
                    return profile != null ? new List<CreatorResult> { profile } : new List<CreatorResult>();
                }

                if (query.Length < 3) return new List<CreatorResult>();

                string url = $"{ApiBase}/creators?o=0&n={PageSize}&sort=bookmarked&q={Uri.EscapeDataString(query)}";
                if (!string.IsNullOrWhiteSpace(service) && Services.Contains(service)) url += $"&service={service}";

                var resp = await GetAsync(url, ct);
                if (!resp.IsJson || (int)resp.Status >= 400) return new List<CreatorResult>();

                var root = JsonNode.Parse(resp.Body);
                return ParseCreators(root?["creators"] as JsonArray);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError($"cum.st creator search error: {ex.Message}");
                return new List<CreatorResult>();
            }
        }

        public async Task<CreatorResult> FetchProfileAsync(string service, string id, CancellationToken ct = default)
        {
            var resp = await GetAsync($"{ApiBase}/{service}/user/{Uri.EscapeDataString(id)}/profile", ct);
            if (!resp.IsJson || (int)resp.Status >= 400) return null;

            var node = JsonNode.Parse(resp.Body);
            return node == null ? null : ParseCreator(node);
        }

        /// <summary>Username -> creator id (exact, case-insensitive match). Null when there's no match.</summary>
        private async Task<string> ResolveCreatorIdAsync(string service, string name, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length < 3) return null;

            var matches = await SearchCreatorsAsync(name, service, ct);
            return matches.FirstOrDefault(c =>
                string.Equals(c.Service, service, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        private List<CreatorResult> ParseCreators(JsonArray array)
        {
            var results = new List<CreatorResult>();
            if (array == null) return results;

            foreach (var node in array)
            {
                try
                {
                    var creator = node == null ? null : ParseCreator(node);
                    if (creator != null) results.Add(creator);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Failed to parse cum.st creator: {ex.Message}");
                }
            }

            return results;
        }

        private static CreatorResult ParseCreator(JsonNode node)
        {
            string id = node["id"]?.ToString();
            string service = node["service"]?.ToString();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(service)) return null;

            return new CreatorResult
            {
                Id = id,
                Name = node["name"]?.ToString() ?? id,
                Service = service,
                ProfileIconUrl = $"https://{ImageDomain}/creator/{service}/{id}/avatar.webp",
                Updated = FromUnix(node["updated"]),
                Indexed = FromUnix(node["indexed"]),
                Favorited = (int?)node["bookmarked"] ?? 0
            };
        }

        // ------------------------------------------------------------------
        // URLs
        // ------------------------------------------------------------------

        public static bool IsCumstUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            string host = uri.Host.ToLowerInvariant();
            return host == Domain || host.EndsWith("." + Domain);
        }

        /// <summary>
        /// Reads https://cum.st/[lang/]creators/{service}/{id}[/post/{postId}].
        /// </summary>
        public static bool TryParseCreatorUrl(string text, out string service, out string creatorId, out string postId)
        {
            service = creatorId = postId = null;
            if (!IsCumstUrl(text)) return false;

            var match = Regex.Match(new Uri(text).AbsolutePath,
                @"/creators/(?<svc>[a-z]+)/(?<id>[\w\-:.]+)(?:/post/(?<post>[\w\-:.]+))?",
                RegexOptions.IgnoreCase);

            if (!match.Success) return false;

            service = match.Groups["svc"].Value.ToLowerInvariant();
            creatorId = match.Groups["id"].Value;
            postId = match.Groups["post"].Success ? match.Groups["post"].Value : null;
            return true;
        }

        public static string ThumbnailUrl(string sha256) =>
            string.IsNullOrWhiteSpace(sha256) ? null : $"https://{ImageDomain}/thumbnail/{sha256}/preview.webp";

        /// <summary>
        /// Direct file URL for an attachment. Picks the "original.*" variant when the API lists
        /// variants, otherwise the largest one, otherwise builds "original" + the file's extension.
        /// </summary>
        public static string BuildMediaUrl(JsonNode attachment)
        {
            string key = attachment?["storageKey"]?.ToString();
            if (string.IsNullOrWhiteSpace(key)) key = attachment?["sha256"]?.ToString();
            if (string.IsNullOrWhiteSpace(key)) return null;

            string variant = null;
            if (attachment["variants"] is JsonArray variants && variants.Count > 0)
            {
                var named = variants.Where(v => v != null && !string.IsNullOrWhiteSpace(v["name"]?.ToString())).ToList();
                variant = named.FirstOrDefault(v => v["name"].ToString().StartsWith("original.", StringComparison.OrdinalIgnoreCase))?["name"]?.ToString()
                          ?? named.OrderByDescending(v => (long?)v["bytes"] ?? 0).FirstOrDefault()?["name"]?.ToString();
            }

            variant ??= "original" + GuessExtension(attachment["mimeType"]?.ToString(), attachment["originalFilename"]?.ToString(), attachment["kind"]?.ToString());

            return $"https://{CdnDomain}/media/{key}/{variant}";
        }

        private static string GuessExtension(string mimeType, string originalFilename, string kind)
        {
            switch (mimeType?.ToLowerInvariant())
            {
                case "video/mp4": return ".mp4";
                case "video/quicktime": return ".mov";
                case "video/webm": return ".webm";
                case "video/x-matroska": return ".mkv";
                case "image/jpeg": return ".jpg";
                case "image/png": return ".png";
                case "image/webp": return ".webp";
                case "image/gif": return ".gif";
            }

            string ext = string.IsNullOrWhiteSpace(originalFilename) ? "" : Path.GetExtension(originalFilename).ToLowerInvariant();
            if (ext == ".m4v") ext = ".mp4";
            if (!string.IsNullOrEmpty(ext)) return ext;

            return kind == "video" ? ".mp4" : ".jpg";
        }

        // ------------------------------------------------------------------
        // Images (used by the page's ProxyImage handler)
        // ------------------------------------------------------------------

        public static async Task<(byte[] Data, string ContentType)?> FetchImageAsync(string url, ILogger logger, CancellationToken ct = default)
        {
            await _imageGate.WaitAsync(ct);
            try
            {
                var api = new CumstAPI(logger);
                var resp = await api.SendAsync(url, "image/avif,image/webp,image/apng,image/*,*/*;q=0.8", asBytes: true, ct);

                if ((int)resp.Status >= 400 || resp.Bytes == null || resp.Bytes.Length == 0) return null;
                if (resp.ContentType != null && !resp.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;

                return (resp.Bytes, resp.ContentType ?? "image/webp");
            }
            finally
            {
                _imageGate.Release();
            }
        }

        /// <summary>
        /// "name=value; ..." for the DDoS-Guard cookies this route holds for <paramref name="url"/>
        /// (empty when none were needed). The downloader hands this to the file request.
        /// </summary>
        public string CookieHeaderFor(string url)
        {
            var jar = GetClient().Jar;
            return jar.GetCookieHeader(new Uri(url));
        }

        // ------------------------------------------------------------------
        // HTTP core (DDoS-Guard aware)
        // ------------------------------------------------------------------

        private sealed class HttpResult
        {
            public HttpStatusCode Status { get; init; }
            public string Body { get; init; } = "";
            public byte[] Bytes { get; init; }
            public string ContentType { get; init; }
            public bool IsJson => ContentType != null && ContentType.Contains("json", StringComparison.OrdinalIgnoreCase);
            public bool LooksLikeChallenge =>
                Status == HttpStatusCode.Forbidden ||
                Status == HttpStatusCode.ServiceUnavailable ||
                (int)Status == 429 ||
                ((int)Status < 400 && ContentType != null && ContentType.Contains("html", StringComparison.OrdinalIgnoreCase));
        }

        private Task<HttpResult> GetAsync(string url, CancellationToken ct) =>
            SendAsync(url, "application/json", asBytes: false, ct);

        private async Task<HttpResult> SendAsync(string url, string accept, bool asBytes, CancellationToken ct)
        {
            var first = await SendOnceAsync(url, accept, asBytes, ct);
            if (!first.LooksLikeChallenge) return first;

            _logger.LogInformation($"[cum.st] DDoS-Guard answered {(int)first.Status} for {url}; fetching its cookies with a browser.");

            if (!await PrimeCookiesAsync(ct)) return first;
            return await SendOnceAsync(url, accept, asBytes, ct);
        }

        private async Task<HttpResult> SendOnceAsync(string url, string accept, bool asBytes, CancellationToken ct)
        {
            var client = GetClient().Client;

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd(accept);
            request.Headers.Referrer = new Uri($"https://{Domain}/");

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            string contentType = response.Content.Headers.ContentType?.MediaType;

            if (asBytes)
            {
                return new HttpResult
                {
                    Status = response.StatusCode,
                    Bytes = await response.Content.ReadAsByteArrayAsync(ct),
                    ContentType = contentType
                };
            }

            return new HttpResult
            {
                Status = response.StatusCode,
                Body = await response.Content.ReadAsStringAsync(ct),
                ContentType = contentType
            };
        }

        private string RouteKey => _proxyUrl ?? "direct";

        private (HttpClient Client, CookieContainer Jar) GetClient()
        {
            return _clients.GetOrAdd(RouteKey, _ =>
            {
                var jar = new CookieContainer();
                var handler = new HttpClientHandler
                {
                    CookieContainer = jar,
                    UseCookies = true,
                    AutomaticDecompression = DecompressionMethods.All
                };

                if (_proxyUrl != null)
                {
                    handler.Proxy = new WebProxy(_proxyUrl);
                    handler.UseProxy = true;
                }

                var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
                client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
                client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
                return (client, jar);
            });
        }

        /// <summary>
        /// Opens https://cum.st/ in a headless browser (same route as the HTTP client) and copies
        /// the DDoS-Guard cookies into this route's jar. At most once a minute per route.
        /// </summary>
        private async Task<bool> PrimeCookiesAsync(CancellationToken ct)
        {
            await _primeLock.WaitAsync(ct);
            IBrowser browser = null;

            try
            {
                // Another request may have just done it.
                if (_lastPrimed.TryGetValue(RouteKey, out var last) && DateTime.UtcNow - last < TimeSpan.FromMinutes(1))
                    return true;

                await new BrowserFetcher().DownloadAsync();

                var args = new List<string> { "--no-sandbox", "--disable-setuid-sandbox" };
                if (_proxyUrl != null) args.Add($"--proxy-server={_proxyUrl}");

                browser = await Puppeteer.LaunchAsync(new LaunchOptions { Headless = true, Args = args.ToArray() });
                await using var page = await browser.NewPageAsync();
                await page.SetUserAgentAsync(UserAgent);

                await page.GoToAsync($"https://{Domain}/", new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                    Timeout = 45000
                });

                // DDoS-Guard's check page reloads itself once it has set its cookies.
                CookieParam[] cookies = Array.Empty<CookieParam>();
                for (int i = 0; i < 15; i++)
                {
                    cookies = await page.GetCookiesAsync($"https://{Domain}/");
                    if (cookies.Any(c => c.Name.StartsWith("__ddg", StringComparison.OrdinalIgnoreCase))) break;
                    await Task.Delay(1000, ct);
                }

                var jar = GetClient().Jar;
                foreach (var c in cookies)
                {
                    string domain = string.IsNullOrWhiteSpace(c.Domain) ? Domain : c.Domain.TrimStart('.');
                    jar.Add(new Cookie(c.Name, c.Value, string.IsNullOrEmpty(c.Path) ? "/" : c.Path, "." + domain));
                }

                _lastPrimed[RouteKey] = DateTime.UtcNow;
                _logger.LogInformation($"[cum.st] Picked up {cookies.Length} cookie(s) from the browser ({RouteKey}).");
                return cookies.Length > 0;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"[cum.st] Browser cookie refresh failed: {ex.Message}");
                return false;
            }
            finally
            {
                if (browser != null) await browser.CloseAsync();
                _primeLock.Release();
            }
        }

        // ------------------------------------------------------------------
        // Small helpers
        // ------------------------------------------------------------------

        private static List<PostResult> Sentinel(string id) => new List<PostResult> { new PostResult { Id = id } };

        private static DateTime FromUnix(JsonNode node)
        {
            long seconds = node == null ? 0 : (long?)node ?? 0;
            return seconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : DateTime.MinValue;
        }

        private static int ReadOffset(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return 0;
            var m = Regex.Match(url, @"[?&]o=(?<o>\d+)");
            return m.Success && int.TryParse(m.Groups["o"].Value, out int o) ? o : 0;
        }

        private static string ReadError(string body)
        {
            try { return JsonNode.Parse(body)?["error"]?.ToString(); }
            catch { return null; }
        }

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "...";
    }
}
