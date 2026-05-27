using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;

namespace Siphon.Services.LookupServices
{
    public class Rule34API
    {
        private readonly ILogger<Rule34API> _logger;
        private readonly HttpClient _httpClient;
        private readonly string _userId;
        private readonly string _apiKey;

        public Rule34API(ILogger<Rule34API> logger, string userId, string apiKey)
        {
            _logger = logger;
            _userId = userId;
            _apiKey = apiKey;

            // Hooking into the local Tor SOCKS5 proxy for the HttpClient API attempts
            var proxy = new WebProxy("socks5://127.0.0.1:9050");
            var handler = new HttpClientHandler
            {
                Proxy = proxy,
                UseProxy = true,
                AutomaticDecompression = DecompressionMethods.All
            };

            _httpClient = new HttpClient(handler);
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");

            _logger.LogInformation("[Rule34API] Initialized with UserID: {UserId}, ApiKey Provided: {HasKey}. Routing via Tor SOCKS5 Proxy (127.0.0.1:9050).",
                string.IsNullOrWhiteSpace(userId) ? "None" : userId,
                !string.IsNullOrWhiteSpace(apiKey));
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
            public double VideoDuration { get; set; } = 0;
            public DateTime Published { get; set; }
        }

        public async Task<List<PostResult>> FetchPostsAsync(string tags, int offset)
        {
            try
            {
                int limit = 50;
                string tagQuery = string.IsNullOrWhiteSpace(tags) ? "index" : Uri.EscapeDataString(tags);
                bool attemptAuth = !string.IsNullOrWhiteSpace(_userId) && !string.IsNullOrWhiteSpace(_apiKey);

                if (!attemptAuth)
                {
                    _logger.LogWarning("[Rule34API] API credentials missing. Cannot execute authenticated API fetch.");
                    return new List<PostResult>();
                }

                int pid = offset / limit;
                string apiUrl = $"https://api.rule34.xxx/index.php?page=dapi&s=post&q=index&json=1&limit={limit}&pid={pid}&tags={tagQuery}&user_id={_userId}&api_key={_apiKey}";

                _logger.LogInformation($"[Rule34API] Attempting authenticated API fetch via Tor for tags: '{tags}', Offset: {offset}");
                var response = await _httpClient.GetAsync(apiUrl);

                // Read the raw content BEFORE throwing a success status error so we can log it
                string jsonContent = await response.Content.ReadAsStringAsync();

                // --- DEBUG LOGGING ADDED HERE ---
                _logger.LogInformation($"[DEBUG] Rule34API - HTTP Status: {(int)response.StatusCode} {response.ReasonPhrase}");
                string logSafeContent = jsonContent.Length > 1000 ? jsonContent.Substring(0, 1000) + "... [TRUNCATED]" : jsonContent;
                _logger.LogInformation($"[DEBUG] Rule34API - Raw API Response: {logSafeContent}");
                // --------------------------------

                if (response.IsSuccessStatusCode)
                {
                    if (!jsonContent.Contains("Missing authentication"))
                    {
                        return ParseJsonPayload(jsonContent);
                    }
                    _logger.LogError("[Rule34API] Auth error detected in API payload. Keys may be invalid.");
                }
                else
                {
                    _logger.LogError($"[Rule34API] API request failed with HTTP {(int)response.StatusCode}.");
                }

                return new List<PostResult>();
            }
            catch (Exception ex)
            {
                _logger.LogError($"[Rule34API] Critical Fetch Error: {ex.Message}\n{ex.StackTrace}");
                return new List<PostResult>();
            }
        }

        private List<PostResult> ParseJsonPayload(string jsonContent)
        {
            if (string.IsNullOrWhiteSpace(jsonContent) || jsonContent == "[]")
            {
                return new List<PostResult>() { new PostResult { Id = "End Of Posts" } };
            }

            JsonArray postsArray;
            try
            {
                var rootNode = JsonNode.Parse(jsonContent);
                postsArray = rootNode as JsonArray;
            }
            catch (Exception parseEx)
            {
                _logger.LogWarning($"[Rule34API] Exception parsing JSON: {parseEx.Message}. Raw data: {jsonContent}");
                return new List<PostResult>();
            }

            if (postsArray == null) return new List<PostResult>();

            _logger.LogInformation($"[Rule34API] Successfully parsed {postsArray.Count} raw posts via JSON API.");
            var resultsBag = new ConcurrentBag<PostResult>();

            Parallel.ForEach(postsArray, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, node =>
            {
                try
                {
                    string id = node["id"]?.ToString();
                    string fileUrl = node["file_url"]?.ToString() ?? "";
                    string tagsList = node["tags"]?.ToString() ?? "Untitled";
                    bool hasVideo = fileUrl.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || fileUrl.EndsWith(".webm", StringComparison.OrdinalIgnoreCase);

                    var post = new PostResult
                    {
                        Id = id,
                        Title = tagsList.Length > 50 ? tagsList.Substring(0, 47) + "..." : tagsList,
                        User = node["owner"]?.ToString() ?? "Rule34",
                        Service = "rule34",
                        // Make the OriginalUrl the direct CDN file link so downloads bypass the HTML page lookup entirely
                        OriginalUrl = !string.IsNullOrWhiteSpace(fileUrl) ? fileUrl : $"https://rule34.xxx/index.php?page=post&s=view&id={id}",
                        AttachmentCount = 1,
                        HasVideo = hasVideo,
                        FirstVideoUrl = hasVideo ? fileUrl : null,
                        ThumbnailUrl = node["preview_url"]?.ToString() ?? fileUrl,
                        VideoDuration = 0
                    };

                    if (long.TryParse(node["change"]?.ToString(), out long unixTime))
                    {
                        post.Published = DateTimeOffset.FromUnixTimeSeconds(unixTime).DateTime;
                    }
                    else
                    {
                        post.Published = DateTime.Now;
                    }

                    resultsBag.Add(post);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"[Rule34API] Failed to parse individual JSON post. Error: {ex.Message}");
                }
            });

            return resultsBag.OrderByDescending(x => x.Published).ToList();
        }
    }
}