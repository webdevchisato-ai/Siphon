// Services/LookupServices/PawchiveAPI.cs
using Siphon.Services.Vpn;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Services.LookupServices
{
    /// <summary>
    /// Pawchive lookup. Same shape as KemonoAPI, with these differences in the site itself:
    /// no browser priming is needed, videos name their own file server, there is no
    /// post-count endpoint, and an unknown creator returns an empty list instead of a 404.
    /// All traffic goes through the Pawchive VPN connection and identifies itself honestly,
    /// as the site's file servers ask (no pretending to be a browser).
    /// </summary>
    public class PawchiveAPI
    {
        private const string Domain = "pawchive.pw";
        private const string ImageDomain = "img.pawchive.pw";

        // Add a contact to this if you want the site to be able to reach you instead of blocking you.
        public const string UserAgent = "Siphon/1.0 (personal media archiver)";

        // The caller advances Offset in steps of 50, so one "page" == 50 posts.
        private const int PageSize = 50;

        // The site asks for no more than 1 request a second
        private static readonly SemaphoreSlim _apiGate = new(1, 1);
        private static DateTime _lastApiRequest = DateTime.MinValue;

        // ...and no more than 5 downloads at once (used for thumbnails)
        private static readonly SemaphoreSlim _imageGate = new(5, 5);
        private static readonly HttpClient _imageClient = CreateClient(null, TimeSpan.FromSeconds(30));

        private readonly ILogger<PawchiveAPI> _logger;
        private readonly string _sessionCookie;

        /// <summary>
        /// Total page count for the lookup that just ran, or -1 when unknown.
        /// Read by ExternalIntegrationsModel to build the page selector.
        /// </summary>
        public int LastKnownPageCount { get; private set; } = -1;

        /// <summary>
        /// True when LastKnownPageCount came from a real total, false when it was
        /// inferred from a short final page (i.e. it's a floor, not a total).
        /// </summary>
        public bool LastPageCountIsExact { get; private set; } = false;

        public PawchiveAPI(ILogger<PawchiveAPI> logger, string sessionCookie)
        {
            _logger = logger;
            _sessionCookie = sessionCookie;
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
            public DateTime Published { get; set; }
        }

        public class CreatorResult
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string Service { get; set; } = "";
            public string ProfileIconUrl { get; set; } = "";
            public DateTime Updated { get; set; }
            public DateTime Indexed { get; set; }
            public int Favorited { get; set; }
        }

        /// <summary>True for pawchive.pw and its subdomains (img, n1, n2...).</summary>
        public static bool IsPawchiveUrl(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Host.Equals(Domain, StringComparison.OrdinalIgnoreCase) ||
             uri.Host.EndsWith("." + Domain, StringComparison.OrdinalIgnoreCase));

        /// <summary>Thumbnail / avatar download for the page's image proxy.</summary>
        public static async Task<(byte[] Data, string ContentType)?> FetchImageAsync(string url, CancellationToken token)
        {
            await _imageGate.WaitAsync(token);
            try
            {
                using var response = await _imageClient.GetAsync(url, token);
                if (!response.IsSuccessStatusCode) return null;

                var data = await response.Content.ReadAsByteArrayAsync(token);
                return (data, response.Content.Headers.ContentType?.ToString() ?? "image/jpeg");
            }
            finally
            {
                _imageGate.Release();
            }
        }

        public async Task<List<PostResult>> FetchPostsAsync(string serviceType, string searchUser, int offset)
        {
            searchUser = searchUser?.Trim() ?? "";
            bool isUserFeed = searchUser.Length > 0 && serviceType != "all";

            try
            {
                using var client = CreateClient(_sessionCookie, TimeSpan.FromSeconds(60));

                string apiUrl = BuildApiUrl(serviceType, searchUser, offset);
                _logger.LogInformation("Fetching Pawchive API: {Url}", apiUrl);

                var (status, body) = await GetAsync(client, apiUrl);

                if (status != HttpStatusCode.OK)
                {
                    _logger.LogError("Pawchive API Request Failed: {Status}. Response: {Body}", status, body);

                    // The global feed stops at a maximum offset
                    if (body.Contains("too large")) return Marker("End Of Posts");
                    if (status == HttpStatusCode.NotFound) return Marker("Not Found");
                    return Marker($"Pawchive Error: HTTP {(int)status}");
                }

                var posts = ParsePosts(body, serviceType, searchUser);
                if (posts == null) return Marker("Pawchive Error: unexpected response");

                if (posts.Count == 0)
                {
                    // An unknown creator also gives an empty list, so ask for the profile
                    if (offset == 0 && isUserFeed)
                    {
                        var (profileStatus, _) = await GetAsync(client, $"{UserUrl(serviceType, searchUser, api: true)}/profile");
                        if (profileStatus == HttpStatusCode.NotFound) return Marker("Not Found");
                    }

                    return Marker("End Of Posts");
                }

                await UpdatePageCountAsync(client, serviceType, searchUser, isUserFeed, offset, posts.Count);
                return posts;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Pawchive Fetch Error");
                return Marker("Pawchive Error: could not connect. Check the Pawchive connection in the VPN menu");
            }
        }

        public async Task<List<CreatorResult>> FetchCreatorsAsync()
        {
            try
            {
                // The full list is large (16 MB+)
                using var client = CreateClient(_sessionCookie, TimeSpan.FromMinutes(3));

                string apiUrl = $"https://{Domain}/api/v1/creators";
                _logger.LogInformation("Fetching Pawchive Creators API: {Url}", apiUrl);

                var (status, body) = await GetAsync(client, apiUrl);
                if (status != HttpStatusCode.OK)
                {
                    _logger.LogError("Pawchive API Creators Request Failed: {Status}. Response: {Body}", status, body);
                    return new List<CreatorResult>();
                }

                return ParseCreators(body);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Pawchive Creators Fetch Error. Check the Pawchive connection in the VPN menu.");
                return new List<CreatorResult>();
            }
        }

        // ---------- helpers ----------

        private static HttpClient CreateClient(string? sessionCookie, TimeSpan timeout)
        {
            var cookies = new CookieContainer();
            if (!string.IsNullOrWhiteSpace(sessionCookie))
            {
                // Scoped to the main site, so it is never sent to the file or image servers
                cookies.Add(new Uri($"https://{Domain}/"), new Cookie("session", sessionCookie));
            }

            var handler = new SocketsHttpHandler
            {
                Proxy = new WebProxy(VpnService.PawchiveProxy),
                UseProxy = true,
                CookieContainer = cookies,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2) // picks up a VPN switch
            };

            var client = new HttpClient(handler) { Timeout = timeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            return client;
        }

        private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string url)
        {
            await _apiGate.WaitAsync();
            try
            {
                var wait = _lastApiRequest.AddSeconds(1) - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                _lastApiRequest = DateTime.UtcNow;
            }
            finally
            {
                _apiGate.Release();
            }

            using var response = await client.GetAsync(url);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        private static List<PostResult> Marker(string id) => new() { new PostResult { Id = id } };

        private static string UserUrl(string serviceType, string searchUser, bool api) =>
            $"https://{Domain}{(api ? "/api/v1" : "")}/{serviceType}/user/{Uri.EscapeDataString(searchUser)}";

        private static string BuildApiUrl(string serviceType, string searchUser, int offset)
        {
            if (searchUser.Length > 0 && serviceType != "all")
            {
                string url = $"{UserUrl(serviceType, searchUser, api: true)}/posts";
                if (offset > 0) url += $"?o={offset}";
                return url;
            }
            else
            {
                string url = $"https://{Domain}/api/v1/posts?o={offset}";
                if (searchUser.Length > 0) url += $"&q={Uri.EscapeDataString(searchUser)}";
                return url;
            }
        }

        /// <summary>
        /// The API has no post count, but the creator's web page says "Showing 1 - 50 of N".
        /// Otherwise a short page is treated as the last one.
        /// </summary>
        private async Task UpdatePageCountAsync(
            HttpClient client, string serviceType, string searchUser, bool isUserFeed, int offset, int returnedCount)
        {
            if (returnedCount < PageSize)
            {
                LastKnownPageCount = (offset / PageSize) + 1;
                LastPageCountIsExact = false;
            }

            if (!isUserFeed) return;

            try
            {
                var (status, html) = await GetAsync(client, UserUrl(serviceType, searchUser, api: false));
                if (status != HttpStatusCode.OK) return;

                var match = Regex.Match(html, @"Showing\s+\d+\s*-\s*\d+\s+of\s+(?<t>\d+)");
                if (!match.Success || !int.TryParse(match.Groups["t"].Value, out int total) || total <= 0) return;

                LastKnownPageCount = (int)Math.Ceiling(total / (double)PageSize);
                LastPageCountIsExact = true;

                _logger.LogInformation("[Pawchive] {Service}/{User} has {Total} posts ({Pages} pages).",
                    serviceType, searchUser, total, LastKnownPageCount);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Pawchive] Failed to read post count: {Error}", ex.Message);
            }
        }

        private List<PostResult>? ParsePosts(string jsonContent, string serviceType, string searchUser)
        {
            JsonArray? postsArray;
            try
            {
                postsArray = JsonNode.Parse(jsonContent) as JsonArray;
            }
            catch
            {
                _logger.LogError("Failed to parse Pawchive JSON.");
                return null;
            }

            if (postsArray == null) return null;

            var results = new List<PostResult>();

            foreach (var node in postsArray)
            {
                if (node == null) continue;

                try
                {
                    string service = node["service"]?.ToString() ?? serviceType;
                    string userId = node["user"]?.ToString() ?? searchUser;
                    string postId = node["id"]?.ToString() ?? "";
                    var attachments = node["attachments"] as JsonArray;

                    var post = new PostResult
                    {
                        Id = postId,
                        Title = node["title"]?.ToString() ?? "Untitled",
                        User = userId,
                        Service = service,
                        Published = DateTime.TryParse(node["published"]?.ToString(), out var d) ? d : DateTime.Now,
                        AttachmentCount = attachments?.Count ?? 0,
                        OriginalUrl = $"https://{Domain}/{service}/user/{userId}/post/{postId}"
                    };

                    var files = new List<JsonNode?> { node["file"] };
                    if (attachments != null) files.AddRange(attachments);

                    foreach (var file in files)
                    {
                        string? path = file?["path"]?.ToString();
                        if (string.IsNullOrEmpty(path)) continue;

                        if (IsImage(path)) post.ThumbnailUrl ??= ThumbnailFor(path);
                        if (IsVideo(path)) post.FirstVideoUrl ??= VideoUrlFor(file!);
                    }

                    post.HasVideo = post.FirstVideoUrl != null;
                    results.Add(post);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Failed to parse Pawchive post: {Error}", ex.Message);
                }
            }

            return results.OrderByDescending(x => x.Published).ToList();
        }

        // Thumbnails are stored by the file's hash name: /thumbnail/data/ab/cd/abcd....jpg
        private static string? ThumbnailFor(string path)
        {
            string name = Path.GetFileName(path);
            return name.Length < 5 ? null : $"https://{ImageDomain}/thumbnail/data/{name[..2]}/{name[2..4]}/{name}";
        }

        // Videos live on whichever file server the post names (n1, n2...). Without one there is no URL.
        private static string? VideoUrlFor(JsonNode file)
        {
            string? server = file["server"]?.ToString();
            string? path = file["path"]?.ToString();
            if (!IsPawchiveUrl(server) || string.IsNullOrEmpty(path)) return null;

            string url = $"{server!.TrimEnd('/')}/data{path}";
            string? name = file["name"]?.ToString();
            return string.IsNullOrEmpty(name) ? url : $"{url}?f={Uri.EscapeDataString(name)}";
        }

        private List<CreatorResult> ParseCreators(string jsonContent)
        {
            JsonArray? creatorsArray;
            try
            {
                creatorsArray = JsonNode.Parse(jsonContent) as JsonArray;
            }
            catch
            {
                _logger.LogError("Failed to parse Pawchive Creators JSON.");
                return new List<CreatorResult>();
            }

            if (creatorsArray == null)
            {
                _logger.LogWarning("No valid array found in Pawchive Creators response.");
                return new List<CreatorResult>();
            }

            var results = new List<CreatorResult>(creatorsArray.Count);

            foreach (var node in creatorsArray)
            {
                if (node == null) continue;

                try
                {
                    string service = node["service"]?.ToString() ?? "";
                    string id = node["id"]?.ToString() ?? "";

                    results.Add(new CreatorResult
                    {
                        Id = id,
                        Name = node["name"]?.ToString() ?? id,
                        Service = service,
                        ProfileIconUrl = $"https://{Domain}/icons/{service}/{id}",
                        Updated = FromUnix(node["updated"]),
                        Indexed = FromUnix(node["indexed"]),
                        Favorited = int.TryParse(node["favorited"]?.ToString(), out var favs) ? favs : 0
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Failed to parse Pawchive creator: {Error}", ex.Message);
                }
            }

            return results;
        }

        private static DateTime FromUnix(JsonNode? node) =>
            DateTimeOffset.FromUnixTimeSeconds(long.TryParse(node?.ToString(), out var ts) ? ts : 0).DateTime;

        private static bool IsImage(string path) =>
            Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif";

        private static bool IsVideo(string path) =>
            Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".mkv" or ".webm" or ".mov" or ".m4v";
    }
}
