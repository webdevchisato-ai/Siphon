// Services/LookupServices/CoomerAPI.cs
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Services.LookupServices
{
    public class CoomerAPI
    {
        private readonly ILogger<CoomerAPI> _logger;
        private readonly string _sessionCookie;
        private const string Domain = "coomer.st";
        private const string ImageDomain = "img.coomer.st";

        // The caller advances Offset in steps of 50, so one "page" == 50 posts.
        private const int PageSize = 50;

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

        public CoomerAPI(ILogger<CoomerAPI> logger, string sessionCookie)
        {
            _logger = logger;
            _sessionCookie = sessionCookie;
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

        public async Task<List<PostResult>> FetchPostsAsync(string serviceType, string searchUser, int offset)
        {
            IBrowser browser = null;
            try
            {
                var browserFetcher = new BrowserFetcher();
                await browserFetcher.DownloadAsync();

                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
                });

                await using var page = await browser.NewPageAsync();

                string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
                await page.SetUserAgentAsync(userAgent);

                // Inject session cookie if available
                if (!string.IsNullOrWhiteSpace(_sessionCookie))
                {
                    await page.SetCookieAsync(new CookieParam
                    {
                        Name = "session",
                        Value = _sessionCookie,
                        Domain = $".{Domain}",
                        Path = "/",
                        Secure = true
                    });
                }

                // Navigate to homepage to prime cookies/Cloudflare
                await page.GoToAsync($"https://{Domain}", new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded }
                });

                // Extract fresh cookies
                var browserCookies = await page.GetCookiesAsync($"https://{Domain}");

                // Build API URL
                string apiUrl = BuildApiUrl(serviceType, searchUser, offset);

                _logger.LogInformation($"Fetching Coomer API: {apiUrl}");

                // Setup HttpClient with cookies
                var handler = new HttpClientHandler
                {
                    CookieContainer = new CookieContainer(),
                    UseCookies = true,
                    AutomaticDecompression = DecompressionMethods.All
                };

                foreach (var c in browserCookies)
                {
                    handler.CookieContainer.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain));
                }

                using var client = new HttpClient(handler);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
                client.DefaultRequestHeaders.Referrer = new Uri($"https://{Domain}/");
                client.DefaultRequestHeaders.Accept.Clear();
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/css"));

                var response = await client.GetAsync(apiUrl);
                string jsonContent = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError($"Coomer API Request Failed: {response.StatusCode}. Response: {jsonContent}");

                    string offsetErrorPattern = @"Offset \d+ is bigger than total count \d+";

                    if (jsonContent.Contains("Not Found"))
                    {
                        return new List<PostResult>() { new PostResult { Id = "Not Found" } };
                    }
                    else if (Regex.IsMatch(jsonContent, offsetErrorPattern, RegexOptions.IgnoreCase))
                    {
                        // The error text carries the real total – use it for the page count.
                        var totalMatch = Regex.Match(jsonContent, @"total count (?<t>\d+)", RegexOptions.IgnoreCase);
                        if (totalMatch.Success && int.TryParse(totalMatch.Groups["t"].Value, out int knownTotal) && knownTotal > 0)
                        {
                            LastKnownPageCount = (int)Math.Ceiling(knownTotal / (double)PageSize);
                            LastPageCountIsExact = true;
                        }

                        return new List<PostResult>() { new PostResult { Id = "End Of Posts" } };
                    }
                    else
                    {
                        return new List<PostResult>();
                    }
                }

                var posts = ParsePosts(jsonContent, serviceType, searchUser);
                await UpdatePageCountAsync(client, serviceType, searchUser, offset, posts.Count);
                return posts;
            }
            catch (Exception ex)
            {
                _logger.LogError($"Coomer Fetch Error: {ex.Message}");
                return new List<PostResult>();
            }
            finally
            {
                if (browser != null) await browser.CloseAsync();
            }
        }

        /// <summary>
        /// Works out how many pages this lookup has. Prefers the creator's real post
        /// count from the legacy endpoint; falls back to "a short page is the last
        /// page" when that isn't available (global feeds, older mirrors).
        /// </summary>
        private async Task UpdatePageCountAsync(
            HttpClient client, string serviceType, string searchUser, int offset, int returnedCount)
        {
            int currentPage = (offset / PageSize) + 1;

            // Fallback first so we always have something if the count call fails.
            if (returnedCount < PageSize)
            {
                LastKnownPageCount = currentPage;
                LastPageCountIsExact = false;
            }

            bool isUserFeed = !string.IsNullOrWhiteSpace(searchUser) && serviceType != "all";
            if (!isUserFeed) return;

            try
            {
                string countUrl = $"https://{Domain}/api/v1/{serviceType}/user/{searchUser}/posts-legacy";
                var resp = await client.GetAsync(countUrl);

                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogInformation($"[Coomer] Post-count endpoint unavailable ({(int)resp.StatusCode}); using short-page heuristic.");
                    return;
                }

                string body = await resp.Content.ReadAsStringAsync();
                var node = JsonNode.Parse(body);

                string rawCount = node?["props"]?["count"]?.ToString();
                if (!int.TryParse(rawCount, out int total) || total <= 0) return;

                // We page in 50s regardless of what the API reports as its own limit.
                LastKnownPageCount = (int)Math.Ceiling(total / (double)PageSize);
                LastPageCountIsExact = true;

                _logger.LogInformation($"[Coomer] {serviceType}/{searchUser} has {total} posts ({LastKnownPageCount} pages).");
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"[Coomer] Failed to read post count: {ex.Message}");
            }
        }

        public async Task<List<CreatorResult>> FetchCreatorsAsync()
        {
            IBrowser browser = null;
            try
            {
                var browserFetcher = new BrowserFetcher();
                await browserFetcher.DownloadAsync();

                browser = await Puppeteer.LaunchAsync(new LaunchOptions
                {
                    Headless = true,
                    Args = new[] { "--no-sandbox", "--disable-setuid-sandbox" }
                });

                await using var page = await browser.NewPageAsync();
                string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
                await page.SetUserAgentAsync(userAgent);

                if (!string.IsNullOrWhiteSpace(_sessionCookie))
                {
                    await page.SetCookieAsync(new CookieParam
                    {
                        Name = "session",
                        Value = _sessionCookie,
                        Domain = $".{Domain}",
                        Path = "/",
                        Secure = true
                    });
                }

                await page.GoToAsync($"https://{Domain}", new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded }
                });

                var browserCookies = await page.GetCookiesAsync($"https://{Domain}");

                string apiUrl = $"https://{Domain}/api/v1/creators";
                _logger.LogInformation($"Fetching Coomer Creators API: {apiUrl}");

                var handler = new HttpClientHandler
                {
                    CookieContainer = new CookieContainer(),
                    UseCookies = true,
                    AutomaticDecompression = DecompressionMethods.All
                };

                foreach (var c in browserCookies)
                {
                    handler.CookieContainer.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain));
                }

                using var client = new HttpClient(handler);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
                client.DefaultRequestHeaders.Referrer = new Uri($"https://{Domain}/");
                client.DefaultRequestHeaders.Accept.Clear();
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/css"));

                var response = await client.GetAsync(apiUrl);
                string jsonContent = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError($"Coomer API Creators Request Failed: {response.StatusCode}. Response: {jsonContent}");
                    return new List<CreatorResult>();
                }

                return ParseCreators(jsonContent);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Coomer Creators Fetch Error: {ex.Message}");
                return new List<CreatorResult>();
            }
            finally
            {
                if (browser != null) await browser.CloseAsync();
            }
        }

        private string BuildApiUrl(string serviceType, string searchUser, int offset)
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

        private List<PostResult> ParsePosts(string jsonContent, string serviceType, string searchUser)
        {
            JsonNode rootNode;
            try
            {
                rootNode = JsonNode.Parse(jsonContent);
            }
            catch
            {
                _logger.LogError("Failed to parse Coomer JSON.");
                return new List<PostResult>();
            }

            JsonArray postsArray = null;
            if (rootNode is JsonArray arr) postsArray = arr;
            else if (rootNode is JsonObject obj && obj.ContainsKey("results") && obj["results"] is JsonArray resultsArr)
                postsArray = resultsArr;
            else if (rootNode is JsonObject objPosts && objPosts.ContainsKey("posts") && objPosts["posts"] is JsonArray postsInner)
                postsArray = postsInner;

            if (postsArray == null)
            {
                _logger.LogWarning($"No valid post array found in Coomer response.");
                return new List<PostResult>();
            }

            var resultsBag = new ConcurrentBag<PostResult>();

            Parallel.ForEach(postsArray, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, node =>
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
                        Published = DateTime.TryParse(node["published"]?.ToString(), out var d) ? d : DateTime.Now,
                        AttachmentCount = node["attachments"]?.AsArray().Count ?? 0,
                        OriginalUrl = $"https://{Domain}/{service}/user/{userId}/post/{postId}"
                    };

                    string firstVideoUrl = null;
                    string thumbnailUrl = null;

                    var fileNode = node["file"];
                    if (fileNode != null)
                    {
                        string path = fileNode["path"]?.ToString();
                        if (IsImage(path)) thumbnailUrl = $"https://{ImageDomain}/thumbnail/data{path}";
                        if (IsVideo(path)) firstVideoUrl = $"https://{Domain}/data{path}";
                    }

                    var atts = node["attachments"]?.AsArray();
                    if (atts != null)
                    {
                        foreach (var att in atts)
                        {
                            string path = att["path"]?.ToString();
                            if (IsImage(path) && thumbnailUrl == null) thumbnailUrl = $"https://{ImageDomain}/thumbnail/data{path}";
                            if (IsVideo(path) && firstVideoUrl == null) firstVideoUrl = $"https://{Domain}/data{path}";
                        }
                    }

                    post.HasVideo = firstVideoUrl != null;
                    post.FirstVideoUrl = firstVideoUrl;
                    post.ThumbnailUrl = thumbnailUrl ?? firstVideoUrl;

                    resultsBag.Add(post);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Failed to parse Coomer post: {ex.Message}");
                }
            });

            return resultsBag.OrderByDescending(x => x.Published).ToList();
        }

        private List<CreatorResult> ParseCreators(string jsonContent)
        {
            JsonNode rootNode;
            try
            {
                rootNode = JsonNode.Parse(jsonContent);
            }
            catch
            {
                _logger.LogError("Failed to parse Coomer Creators JSON.");
                return new List<CreatorResult>();
            }

            JsonArray creatorsArray = rootNode as JsonArray;

            if (creatorsArray == null)
            {
                _logger.LogWarning($"No valid array found in Coomer Creators response.");
                return new List<CreatorResult>();
            }

            var resultsBag = new ConcurrentBag<CreatorResult>();

            Parallel.ForEach(creatorsArray, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, node =>
            {
                try
                {
                    string service = node["service"]?.ToString();
                    string id = node["id"]?.ToString();

                    var creator = new CreatorResult
                    {
                        Id = id,
                        Name = node["name"]?.ToString() ?? id,
                        Service = service,
                        ProfileIconUrl = $"https://{ImageDomain}/icons/{service}/{id}",
                        Updated = DateTimeOffset.FromUnixTimeSeconds(long.TryParse(node["updated"]?.ToString(), out var tsUp) ? tsUp : 0).DateTime,
                        Indexed = DateTimeOffset.FromUnixTimeSeconds(long.TryParse(node["indexed"]?.ToString(), out var tsIdx) ? tsIdx : 0).DateTime,
                        Favorited = int.TryParse(node["favorited"]?.ToString(), out var favs) ? favs : 0
                    };

                    resultsBag.Add(creator);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Failed to parse Coomer creator: {ex.Message}");
                }
            });

            return resultsBag.ToList();
        }

        private bool IsImage(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext = Path.GetExtension(path.Split('?')[0]).ToLower();
            return new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif" }.Contains(ext);
        }

        private bool IsVideo(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext = Path.GetExtension(path.Split('?')[0]).ToLower();
            return new[] { ".mp4", ".mkv", ".webm", ".mov", ".m4v" }.Contains(ext);
        }

        public string GetSessionCookie() => _sessionCookie;
        public string GetDomain() => Domain;
    }
}