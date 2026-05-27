using Microsoft.Extensions.Logging;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Services.LegacyDownloaders.Video
{
    public class Rule34Downloader
    {
        private string _path, _url;
        private DownloadJob _job;
        private readonly ILogger _logger;
        private readonly string _userId;
        private readonly string _apiKey;

        public Rule34Downloader(string p, string u, DownloadJob job, ILogger logger, string userId = "", string apiKey = "")
        {
            _path = p;
            _url = u;
            _job = job;
            _logger = logger;
            _userId = userId;
            _apiKey = apiKey;
        }

        public async Task Download(CancellationToken token)
        {
            int maxRetries = 5;
            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                token.ThrowIfCancellationRequested();

                string name = "Identifying...";
                string fullPath = null;

                try
                {
                    _job.Status = $"Initializing API Request (Try {attempt})...";
                    _logger.LogInformation($"Attempt {attempt}: Initializing API Request for {_url}");

                    string videoSrc = _url;

                    // We extract just the path to avoid query parameters throwing off the EndsWith check 
                    // (e.g. .mp4?17629815)
                    string urlPath = "";
                    try { urlPath = new Uri(_url).AbsolutePath; }
                    catch { urlPath = _url; }

                    // If it's not a direct link, query the API to get the source
                    if (!urlPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && !urlPath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
                    {
                        _job.Status = "Fetching post data from API...";

                        var idMatch = Regex.Match(_url, @"id=(\d+)");
                        if (!idMatch.Success)
                            throw new Exception("Could not extract Post ID from the provided URL.");

                        string postId = idMatch.Groups[1].Value;
                        string apiUrl = $"https://api.rule34.xxx/index.php?page=dapi&s=post&q=index&json=1&id={postId}&user_id={_userId}&api_key={_apiKey}";

                        var proxy = new WebProxy("socks5://127.0.0.1:9050");
                        var handler = new HttpClientHandler
                        {
                            Proxy = proxy,
                            UseProxy = true,
                            AutomaticDecompression = DecompressionMethods.All
                        };

                        using var client = new HttpClient(handler);
                        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");

                        var response = await client.GetAsync(apiUrl, token);

                        string jsonContent = await response.Content.ReadAsStringAsync(token);

                        _logger.LogInformation($"[DEBUG] Attempt {attempt} - HTTP Status: {(int)response.StatusCode} {response.ReasonPhrase}");
                        string logSafeContent = jsonContent.Length > 1000 ? jsonContent.Substring(0, 1000) + "... [TRUNCATED]" : jsonContent;
                        _logger.LogInformation($"[DEBUG] Attempt {attempt} - Raw API Response: {logSafeContent}");

                        if (!response.IsSuccessStatusCode)
                        {
                            throw new Exception($"HTTP {(int)response.StatusCode} Error. See logs for raw response.");
                        }

                        if (string.IsNullOrWhiteSpace(jsonContent) || jsonContent == "[]" || jsonContent.Contains("Missing authentication"))
                            throw new Exception($"API returned empty, invalid, or unauthorized response. Raw content logged.");

                        var rootNode = JsonNode.Parse(jsonContent);
                        var postsArray = rootNode as JsonArray;

                        if (postsArray == null || postsArray.Count == 0)
                            throw new Exception("No post found for the given ID.");

                        var postNode = postsArray[0];

                        videoSrc = postNode["file_url"]?.ToString();
                        string rawTags = postNode["tags"]?.ToString() ?? "Untitled";

                        if (string.IsNullOrEmpty(videoSrc))
                            throw new Exception("Could not extract a valid download link from the API response.");

                        name = SharedScraperLogic.SanitizeFileName(SharedScraperLogic.CleanTitle(rawTags), _path);
                        if (name.Length > 150) name = name.Substring(0, 150);

                        _logger.LogInformation($"Attempt {attempt}: Extracted title '{name}' and video source '{videoSrc}'");
                    }
                    else
                    {
                        // Fallback if the URL passed was already a direct file URL. We use the existing 
                        // job filename if it has one so we don't wipe out the tags we gathered in the lookup.
                        name = !string.IsNullOrWhiteSpace(_job.Filename) ? _job.Filename : "Rule34_" + DateTime.Now.Ticks;
                    }

                    token.ThrowIfCancellationRequested();

                    fullPath = Path.Combine(_path, $"{name}.mp4");
                    _job.FinalFilePath = fullPath;

                    _job.Status = "Starting download...";
                    await SharedScraperLogic.DownloadWithProgressAsync(videoSrc, fullPath, _url, name, attempt, _job, token);

                    _logger.LogInformation($"Attempt {attempt}: Download completed successfully for {_url}");

                    return;
                }
                catch (OperationCanceledException)
                {
                    _logger.LogWarning($"Download canceled for {_url}");
                    if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath)) try { File.Delete(fullPath); } catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Attempt {attempt}: Error fetching/downloading {_url}");
                    if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath)) try { File.Delete(fullPath); } catch { }

                    if (attempt == maxRetries)
                    {
                        _logger.LogError($"Max retries reached for {_url}. Failing job.");
                        throw;
                    }
                    _job.Status = $"API Error: {ex.Message}. Retrying...";
                    await Task.Delay(2000, token);
                }
            }
        }
    }
}