// Pages/ExternalIntegrations.cshtml.cs
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Siphon.Services;
using Siphon.Services.LegacyDownloaders.Video;
using Siphon.Services.LookupServices;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Siphon.Pages
{
    public class ExternalIntegrationsModel : PageModel
    {
        private readonly ILogger<ExternalIntegrationsModel> _logger;
        private readonly ILogger<KemonoAPI> _kemonoLogger;
        private readonly ILogger<CoomerAPI> _coomerLogger;
        private readonly ILogger<CoomerFansAPI> _coomerFansLogger;
        private readonly ILogger<OnlyFapHouseAPI> _onlyFapHouseLogger;
        private readonly ILogger<Coomer1API> _coomer1Logger;
        private readonly ILogger<Rule34API> _rule34Logger;
        private readonly ILogger<RedditAPI> _redditLogger;
        private readonly ILogger<PawchiveAPI> _pawchiveLogger;
        private readonly ILogger<LeakedZoneAPI> _leakedZoneLogger;
        private readonly ILogger<BunkrAPI> _bunkrLogger;
        private readonly ILogger<NotFansAPI> _notFansLogger;
        private readonly ILogger<BornToBeFuckAPI> _bornToBeFuckLogger;
        private readonly ILogger<CumstAPI> _cumstLogger;
        private readonly DownloadManager _downloadManager;
        private readonly IWebHostEnvironment _env;
        private readonly ICompositeViewEngine _viewEngine;
        private readonly ITempDataProvider _tempDataProvider;
        private readonly UserService _userService;

        private readonly string _configPath;
        private readonly string _redditRegistryPath;

        // One "page" of results everywhere in this page model.
        private const int PageSize = 50;

        // Incremental artist crawl: how many site pages to pull each time the user
        // runs off the end of the cached list, and how many of those top-ups we're
        // willing to do inside a single request.
        private const int ExtendBatchPages = 10;
        private const int MaxExtendRounds = 10;

        [BindProperty] public string _kemonoSession { get; set; } = "";
        [BindProperty] public string _pawchiveSession { get; set; } = "";
        [BindProperty] public string _coomerSession { get; set; } = "";
        [BindProperty] public string _rule34UserId { get; set; } = "";
        [BindProperty] public string _rule34ApiKey { get; set; } = "";
        [BindProperty] public string _phpssessid { get; set; } = "";
        [BindProperty] public string _eprns { get; set; } = "";
        [BindProperty] public string _cfClearence { get; set; } = "";
        [BindProperty] public string _mangaViewCookie { get; set; } = "";
        [BindProperty] public string _hentaiDudeAgent { get; set; } = "";
        [BindProperty] public string _redditCookie { get; set; } = "";
        public int DOWNLOADERThreads { get; set; }

        private static readonly SemaphoreSlim _thumbGenerationLock = new SemaphoreSlim(3);
        private static readonly ConcurrentDictionary<string, double> _durationCache = new ConcurrentDictionary<string, double>();
        private static readonly object _previewCacheLock = new object();

        public ExternalIntegrationsModel(
         ILogger<ExternalIntegrationsModel> logger,
         ILogger<KemonoAPI> kemonoLogger,
         ILogger<CoomerAPI> coomerLogger,
         ILogger<CoomerFansAPI> coomerFansLogger,
         ILogger<OnlyFapHouseAPI> onlyFapHouseLogger,
         ILogger<Coomer1API> coomer1Logger,
         ILogger<Rule34API> rule34Logger,
         ILogger<RedditAPI> redditLogger,
         ILogger<PawchiveAPI> pawchiveLogger,
         ILogger<LeakedZoneAPI> leakedZoneLogger,
         ILogger<BunkrAPI> bunkrLogger,
         ILogger<NotFansAPI> notFansLogger,
         ILogger<BornToBeFuckAPI> bornToBeFuckLogger,
         ILogger<CumstAPI> cumstLogger,
         DownloadManager downloadManager,
         IWebHostEnvironment environment,
         ICompositeViewEngine viewEngine,
         ITempDataProvider tempDataProvider,
         UserService userService)
        {
            _logger = logger;
            _kemonoLogger = kemonoLogger;
            _coomerLogger = coomerLogger;
            _coomerFansLogger = coomerFansLogger;
            _onlyFapHouseLogger = onlyFapHouseLogger;
            _coomer1Logger = coomer1Logger;
            _rule34Logger = rule34Logger;
            _redditLogger = redditLogger;
            _pawchiveLogger = pawchiveLogger;
            _leakedZoneLogger = leakedZoneLogger;
            _bunkrLogger = bunkrLogger;
            _notFansLogger = notFansLogger;
            _bornToBeFuckLogger = bornToBeFuckLogger;
            _cumstLogger = cumstLogger;
            _downloadManager = downloadManager;
            _env = environment;
            _viewEngine = viewEngine;
            _tempDataProvider = tempDataProvider;
            _configPath = Path.Combine(Directory.GetCurrentDirectory(), "Config", "scraper_config.txt");
            _redditRegistryPath = Path.Combine(Directory.GetCurrentDirectory(), "Config", "reddit_registry.json");
            _userService = userService;

            LoadConfig();
            EnsureRegistryExists();
        }

        public List<ExternalPost> Posts { get; set; } = new();
        public List<ExternalCreator> Creators { get; set; } = new();

        /// <summary>
        /// Total page count reported by the source site for the current post lookup.
        /// -1 when the site doesn't tell us. Used to build the page selector.
        /// </summary>
        public int TotalPagesHint { get; set; } = -1;
        public bool TotalPagesExact { get; set; } = false;

        [BindProperty(SupportsGet = true)]
        public string ViewMode { get; set; } = "artists";

        [BindProperty(SupportsGet = true)]
        public string ArtistSortMode { get; set; } = "popularity";

        [BindProperty(SupportsGet = true)]
        public bool ReturnToArtists { get; set; } = false;

        [BindProperty(SupportsGet = true)]
        public int ArtistOffset { get; set; } = 0;

        [BindProperty(SupportsGet = true)]
        public string Site { get; set; } = "kemono.cr";

        [BindProperty(SupportsGet = true)]
        public string ServiceType { get; set; } = "all";

        [BindProperty(SupportsGet = true)]
        public string SearchUser { get; set; }

        [BindProperty(SupportsGet = true)]
        public bool OnlyVideos { get; set; } = false;

        [BindProperty(SupportsGet = true)]
        public int MinAttachments { get; set; } = 0;

        [BindProperty(SupportsGet = true)]
        public int Offset { get; set; } = 0;

        [BindProperty(SupportsGet = true)]
        public bool SearchTriggered { get; set; } = false;

        [BindProperty(SupportsGet = true)]
        public bool EnableVideoLengthFilter { get; set; } = false;

        [BindProperty(SupportsGet = true)]
        public int MinVideoLength { get; set; } = 0;

        [BindProperty(SupportsGet = true)]
        public int MaxVideoLength { get; set; } = 10000;

        [BindProperty(SupportsGet = true)]
        public bool GeneratePreviews { get; set; } = true;

        public bool IsSearchTimeout { get; set; } = false;

        [BindProperty]
        public string TimeOutMessage { get; set; } = "";

        [BindProperty]
        public string TimeOutHeader { get; set; } = "";

        [BindProperty]
        public TimeOutType timeOutType { get; set; }

        [BindProperty]
        public string foundFilesMessage { get; set; } = "";

        public enum TimeOutType
        {
            EndOfPosts,
            NotFound,
            ApiIssue,
            StandardTimeout,
        }

        public class ExternalPost
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public string User { get; set; }
            public string Service { get; set; }
            public string ThumbnailUrl { get; set; }
            public string FirstVideoUrl { get; set; }
            public string OriginalUrl { get; set; }
            public string PreviewUrl { get; set; }
            public int AttachmentCount { get; set; }
            public bool HasVideo { get; set; }
            public DateTime Published { get; set; }
            public double VideoDuration { get; set; } = 0;
            public string PageAfterToken { get; set; }
        }

        public class ExternalCreator
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Service { get; set; }
            public string ProfileIconUrl { get; set; }
            public DateTime Updated { get; set; }
            public DateTime Indexed { get; set; }
            public int Favorited { get; set; }
            public string OriginalUrl { get; set; }

            /// <summary>
            /// Position the creator held in the source site's own listing. Used as a
            /// sort tie-break so sites that don't expose favourites/dates (coomerfans)
            /// still come back in a sensible, stable order instead of shuffled.
            /// </summary>
            public int SortIndex { get; set; } = 0;
        }

        /// <summary>
        /// Bookmark for the incremental artist crawl. Stored in a sidecar file next to
        /// the creators cache so the cache itself stays a plain JSON array (the lookup
        /// services parse it directly).
        /// </summary>
        public class CreatorCrawlState
        {
            public string NextUrl { get; set; }
            public int PagesCrawled { get; set; }
            public DateTime FirstCrawled { get; set; }
        }

        public class SubredditEntry
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Url { get; set; }
            public string SubredditName { get; set; }
        }

        public class AddSubReq
        {
            public string Url { get; set; }
        }

        public void OnGet()
        {
            GeneratePreviews = _userService.GetLookupPreviewGenerationStatus();
        }

        // --- Reddit Registry Handlers ---

        private void EnsureRegistryExists()
        {
            var dir = Path.GetDirectoryName(_redditRegistryPath);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            if (!System.IO.File.Exists(_redditRegistryPath))
            {
                System.IO.File.WriteAllText(_redditRegistryPath, "[]");
            }
        }

        public IActionResult OnGetSubredditRegistry()
        {
            try
            {
                var json = System.IO.File.ReadAllText(_redditRegistryPath);
                var list = JsonSerializer.Deserialize<List<SubredditEntry>>(json) ?? new List<SubredditEntry>();
                return new JsonResult(list.OrderBy(x => x.Name));
            }
            catch
            {
                return new JsonResult(new List<SubredditEntry>());
            }
        }

        public async Task<IActionResult> OnPostAddSubreddit([FromBody] AddSubReq req)
        {
            if (string.IsNullOrWhiteSpace(req?.Url))
                return BadRequest(new { message = "Invalid URL" });

            string url = req.Url.Trim();
            string subName = "";

            var match = System.Text.RegularExpressions.Regex.Match(url, @"/r/([^/]+)");
            if (match.Success)
            {
                subName = match.Groups[1].Value;
            }
            else
            {
                return BadRequest(new { message = "Could not parse subreddit from URL." });
            }

            var entry = new SubredditEntry
            {
                Id = Guid.NewGuid().ToString(),
                Name = subName,
                SubredditName = subName,
                Url = $"https://www.reddit.com/r/{subName}/"
            };

            try
            {
                var json = await System.IO.File.ReadAllTextAsync(_redditRegistryPath);
                var list = JsonSerializer.Deserialize<List<SubredditEntry>>(json) ?? new List<SubredditEntry>();

                if (list.Any(x => x.SubredditName.Equals(subName, StringComparison.OrdinalIgnoreCase)))
                {
                    return BadRequest(new { message = "Subreddit already exists in registry." });
                }

                list.Add(entry);
                await System.IO.File.WriteAllTextAsync(_redditRegistryPath, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));

                return new JsonResult(new { success = true });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = ex.Message });
            }
        }

        public async Task<IActionResult> OnPostEditSubreddit([FromBody] SubredditEntry updatedEntry)
        {
            if (updatedEntry == null || string.IsNullOrWhiteSpace(updatedEntry.Id)) return BadRequest();

            try
            {
                var json = await System.IO.File.ReadAllTextAsync(_redditRegistryPath);
                var list = JsonSerializer.Deserialize<List<SubredditEntry>>(json) ?? new List<SubredditEntry>();

                var existing = list.FirstOrDefault(x => x.Id == updatedEntry.Id);
                if (existing != null)
                {
                    existing.Name = updatedEntry.Name;
                    existing.SubredditName = updatedEntry.SubredditName;
                    existing.Url = $"https://www.reddit.com/r/{updatedEntry.SubredditName}/";

                    await System.IO.File.WriteAllTextAsync(_redditRegistryPath, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
                    return new JsonResult(new { success = true });
                }

                return NotFound();
            }
            catch
            {
                return StatusCode(500);
            }
        }

        public async Task<IActionResult> OnPostDeleteSubreddit([FromBody] SubredditEntry req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Id)) return BadRequest();

            try
            {
                var json = await System.IO.File.ReadAllTextAsync(_redditRegistryPath);
                var list = JsonSerializer.Deserialize<List<SubredditEntry>>(json) ?? new List<SubredditEntry>();

                var itemToRemove = list.FirstOrDefault(x => x.Id == req.Id);
                if (itemToRemove != null)
                {
                    list.Remove(itemToRemove);
                    await System.IO.File.WriteAllTextAsync(_redditRegistryPath, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
                }

                return new JsonResult(new { success = true });
            }
            catch
            {
                return StatusCode(500);
            }
        }

        public async Task<IActionResult> OnGetStreamSearchAsync()
        {
            Response.ContentType = "text/event-stream";

            // Grab the cancellation token that triggers when the client disconnects (e.g., clicks "Load More")
            CancellationToken clientDisconnectedToken = HttpContext.RequestAborted;

            // Important: Thread-safe locking required to prevent ASP.NET Core from throwing
            // 'Concurrent reads or writes are not supported' when our ffmpeg threads try to reply.
            using var sseLock = new SemaphoreSlim(1, 1);

            async Task SendEvent(string type, string payload)
            {
                if (clientDisconnectedToken.IsCancellationRequested) return;

                await sseLock.WaitAsync(clientDisconnectedToken);
                try
                {
                    var json = JsonSerializer.Serialize(new { type, payload });
                    await Response.WriteAsync($"data: {json}\n\n", clientDisconnectedToken);
                    await Response.Body.FlushAsync(clientDisconnectedToken);
                }
                catch (OperationCanceledException)
                {
                    // Client disconnected during write, ignore safely
                }
                finally
                {
                    sseLock.Release();
                }
            }

            // Shared helper so the artists and posts branches emit an identical shape.
            async Task SendPaginationMeta(int currentOffset, int totalItems, int totalPages, bool hasMore, bool approximate)
            {
                int currentPage = (currentOffset / PageSize) + 1;

                await SendEvent("metaOffset", JsonSerializer.Serialize(new
                {
                    nextOffset = currentOffset + PageSize,
                    prevOffset = Math.Max(0, currentOffset - PageSize),
                    currentOffset,
                    pageSize = PageSize,
                    currentPage,
                    totalPages,
                    totalItems,
                    hasMore,
                    approximate
                }));
            }

            TimeOutHeader = "";
            TimeOutMessage = "";
            foundFilesMessage = "";

            string cacheFolder = Path.Combine(_env.WebRootPath, "ExternalIntegrationCache");
            if (!Directory.Exists(cacheFolder)) Directory.CreateDirectory(cacheFolder);

            // --- ARTISTS LOOKUP MODE ---
            if (ViewMode == "artists")
            {
                string cachePath = Path.Combine(cacheFolder, $"Feed_{Site}_Creators.json");
                string statePath = Path.Combine(cacheFolder, $"Feed_{Site}_Creators.state.json");

                List<ExternalCreator> rawCreators = null;
                var crawlState = LoadCrawlState(statePath);

                // The cache grows as you browse, so its mtime keeps moving. Age the cache
                // off the FIRST crawl instead, falling back to mtime for pre-state files.
                bool cacheFresh = System.IO.File.Exists(cachePath) &&
                    (crawlState?.FirstCrawled ?? System.IO.File.GetLastWriteTime(cachePath)) > DateTime.Now.AddDays(-1);

                if (cacheFresh)
                {
                    try
                    {
                        await SendEvent("status", "Checking local cache for artists...");
                        string json = await System.IO.File.ReadAllTextAsync(cachePath, clientDisconnectedToken);
                        rawCreators = JsonSerializer.Deserialize<List<ExternalCreator>>(json);
                        if (rawCreators != null) SearchTriggered = true;
                    }
                    catch { }
                }

                if (rawCreators == null)
                {
                    if (!SearchTriggered) return new EmptyResult();
                    await SendEvent("status", "Contacting API for artists list...");

                    var totalTimeout = TimeSpan.FromMinutes(3);
                    var fetchTask = FetchCreatorsFromApi(Site, message => SendEvent("status", message));
                    var completedFetch = await Task.WhenAny(fetchTask, Task.Delay(totalTimeout, clientDisconnectedToken));

                    if (completedFetch != fetchTask)
                    {
                        if (clientDisconnectedToken.IsCancellationRequested) return new EmptyResult();

                        IsSearchTimeout = true;
                        timeOutType = TimeOutType.StandardTimeout;
                        _logger.LogWarning("Search timed out during API fetch phase.");
                        await SendEvent("error", "Search timed out contacting API.");
                        return new EmptyResult();
                    }
                    else
                    {
                        var fetched = await fetchTask;
                        rawCreators = fetched.creators;

                        if (rawCreators != null && rawCreators.Count > 0)
                        {
                            crawlState = new CreatorCrawlState
                            {
                                NextUrl = fetched.nextUrl,
                                PagesCrawled = fetched.pagesCrawled,
                                FirstCrawled = DateTime.Now
                            };

                            string json = JsonSerializer.Serialize(rawCreators, new JsonSerializerOptions { WriteIndented = true });
                            await System.IO.File.WriteAllTextAsync(cachePath, json, clientDisconnectedToken);
                            await SaveCrawlStateAsync(statePath, crawlState, clientDisconnectedToken);
                        }
                        else
                        {
                            await SendEvent("error", "API returned empty data.");
                            return new EmptyResult();
                        }
                    }
                }

                if (rawCreators == null) rawCreators = new List<ExternalCreator>();

                // Cache files written before SortIndex existed deserialise as all-zero –
                // rebuild the ranking from the stored order so sorting stays stable.
                if (rawCreators.Count > 0 && rawCreators.All(c => c.SortIndex == 0))
                {
                    for (int i = 0; i < rawCreators.Count; i++) rawCreators[i].SortIndex = i;
                }

                // --- LIVE SITE SEARCH -------------------------------------------------
                // The cache only covers however far we've crawled, so a name that isn't in
                // it (e.g. "ahriuwu") would look like "No Artists Found". Ask the site
                // directly and merge anything it returns in ahead of the cache.
                bool liveSearchMerged = false;

                if (!string.IsNullOrWhiteSpace(SearchUser))
                {
                    await SendEvent("status", $"Searching {Site} directly for \"{SearchUser}\"...");

                    var liveTask = SearchCreatorsFromApi(Site, SearchUser, message => SendEvent("status", message));
                    var completedLive = await Task.WhenAny(liveTask, Task.Delay(TimeSpan.FromSeconds(60), clientDisconnectedToken));

                    if (completedLive == liveTask)
                    {
                        var live = await liveTask;
                        if (live.Count > 0)
                        {
                            var known = new HashSet<string>(
                                rawCreators.Select(c => $"{c.Service}/{c.Id}"), StringComparer.OrdinalIgnoreCase);

                            int rank = 0;
                            var merged = new List<ExternalCreator>();

                            foreach (var c in live)
                            {
                                // Negative rank keeps live hits at the top of the tie-break.
                                c.SortIndex = int.MinValue + (rank++);
                                if (known.Add($"{c.Service}/{c.Id}")) merged.Add(c);
                            }

                            if (merged.Count > 0)
                            {
                                rawCreators.InsertRange(0, merged);
                                liveSearchMerged = true;
                                _logger.LogInformation($"Live search added {merged.Count} creator(s) not present in the cache.");
                            }

                            await SendEvent("status", $"Site search returned {live.Count} match(es).");
                        }
                    }
                    else
                    {
                        _logger.LogWarning("Live creator search timed out – falling back to cache only.");
                    }
                }

                // ThenBy(SortIndex) keeps the source site's ordering for sites that don't
                // expose favourites or dates (coomerfans reports 0 / DateTime.MinValue).
                List<ExternalCreator> BuildView(List<ExternalCreator> source)
                {
                    var view = source.AsEnumerable();

                    // LeakedZone's Service values pick a tab (videos / shorts) rather than a network,
                    // so they don't narrow the artist list.
                    if (ServiceType != "all" && !IsLeakedZoneSite(Site))
                    {
                        view = view.Where(c => string.Equals(c.Service, ServiceType, StringComparison.OrdinalIgnoreCase));
                    }

                    if (!string.IsNullOrWhiteSpace(SearchUser))
                    {
                        string needle = SearchUser.Trim();

                        view = view.Where(c =>
                            (c.Name != null && c.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)) ||
                            (c.Id != null && c.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)) ||
                            (c.OriginalUrl != null && c.OriginalUrl.Contains(needle, StringComparison.OrdinalIgnoreCase)));
                    }

                    view = ArtistSortMode switch
                    {
                        "popularity" => view.OrderByDescending(c => c.Favorited).ThenBy(c => c.SortIndex),
                        "indexed" => view.OrderByDescending(c => c.Indexed).ThenBy(c => c.SortIndex),
                        "alphabetical" => view.OrderBy(c => c.Name),
                        "service" => view.OrderBy(c => c.Service).ThenBy(c => c.Name),
                        _ => view.OrderByDescending(c => c.Updated).ThenBy(c => c.SortIndex)
                    };

                    return view.ToList();
                }

                var orderedCreators = BuildView(rawCreators);

                // --- INCREMENTAL CRAWL ------------------------------------------------
                // We only ever cached the first N site pages. If the user has paged to the
                // end of what we hold, go grab the next chunk and append it. Skipped while
                // a name filter is active – live search already covers that case, and
                // crawling blindly hoping to stumble on a name would be slow and futile.
                bool canExtend = SupportsIncrementalCrawl(Site) &&
                                 !liveSearchMerged &&
                                 string.IsNullOrWhiteSpace(SearchUser) &&
                                 crawlState != null;

                int extendRounds = 0;
                bool cacheDirty = false;

                while (canExtend &&
                       extendRounds < MaxExtendRounds &&
                       !string.IsNullOrWhiteSpace(crawlState.NextUrl) &&
                       Offset + PageSize >= orderedCreators.Count &&
                       !clientDisconnectedToken.IsCancellationRequested)
                {
                    extendRounds++;

                    await SendEvent("status",
                        $"Reached the end of the cached artists – fetching {ExtendBatchPages} more pages from {Site}...");

                    var batch = await CrawlMoreCreatorsFromApi(
                        Site, crawlState.NextUrl, ExtendBatchPages, message => SendEvent("status", message));

                    crawlState.NextUrl = batch.nextUrl;
                    crawlState.PagesCrawled += batch.pagesCrawled;

                    var seenKeys = new HashSet<string>(
                        rawCreators.Select(c => $"{c.Service}/{c.Id}"), StringComparer.OrdinalIgnoreCase);

                    int rank = rawCreators.Count;
                    int addedCount = 0;

                    foreach (var creator in batch.creators)
                    {
                        if (!seenKeys.Add($"{creator.Service}/{creator.Id}")) continue;
                        creator.SortIndex = rank++;
                        rawCreators.Add(creator);
                        addedCount++;
                    }

                    _logger.LogInformation(
                        $"Artist crawl extended: +{addedCount} new across {batch.pagesCrawled} pages " +
                        $"(cache now {rawCreators.Count}, more available: {!string.IsNullOrWhiteSpace(crawlState.NextUrl)}).");

                    if (addedCount > 0)
                    {
                        cacheDirty = true;
                        orderedCreators = BuildView(rawCreators);
                    }

                    // Nothing new and nowhere left to go – stop hammering the site.
                    if (addedCount == 0 && batch.pagesCrawled == 0) break;
                }

                if (cacheDirty && !clientDisconnectedToken.IsCancellationRequested)
                {
                    try
                    {
                        string json = JsonSerializer.Serialize(rawCreators, new JsonSerializerOptions { WriteIndented = true });
                        await System.IO.File.WriteAllTextAsync(cachePath, json, clientDisconnectedToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning($"Failed to write extended creators cache: {ex.Message}");
                    }
                }

                if (extendRounds > 0 && !clientDisconnectedToken.IsCancellationRequested)
                {
                    await SaveCrawlStateAsync(statePath, crawlState, clientDisconnectedToken);
                }

                int creatorTotal = orderedCreators.Count;
                int creatorPages = creatorTotal > 0 ? (int)Math.Ceiling(creatorTotal / (double)PageSize) : 0;

                // Clamp instead of rendering an empty grid – this is what made "Load More"
                // look like it wiped the filters.
                if (Offset > 0 && Offset >= creatorTotal)
                {
                    Offset = Math.Max(0, (creatorPages - 1) * PageSize);
                    await SendEvent("info", "Jumped to the last available page of results.");
                }

                Creators = orderedCreators.Skip(Offset).Take(PageSize).ToList();

                // More pages exist if the cache holds them OR the site still has pages we
                // haven't crawled yet – hence hasMore stays true while NextUrl is set.
                bool moreOnSite = SupportsIncrementalCrawl(Site) &&
                                  string.IsNullOrWhiteSpace(SearchUser) &&
                                  crawlState != null &&
                                  !string.IsNullOrWhiteSpace(crawlState.NextUrl);

                await SendPaginationMeta(
                    Offset,
                    creatorTotal,
                    creatorPages,
                    Offset + PageSize < creatorTotal || moreOnSite,
                    moreOnSite);

                await SendEvent("status", "Rendering results...");

                string htmlContent = await RenderPartialToStringAsync("_PostGrid", this);
                await SendEvent("htmlGrid", htmlContent);
                await SendEvent("complete", $"Loaded {Creators.Count} of {creatorTotal} artists.");
                return new EmptyResult();
            }

            // --- POSTS LOOKUP MODE ---
            if (IsCoomerFansFamily(Site) &&
                string.IsNullOrWhiteSpace(SearchUser))
            {
                await SendEvent("warning", $"Select a creator or enter a {CoomerFansFamilyLabel(Site)} profile URL or creator ID/name.");
                return new EmptyResult();
            }

            if (IsBunkrSite(Site) && string.IsNullOrWhiteSpace(SearchUser))
            {
                await SendEvent("warning", "Select an album or enter a Bunkr album URL or ID (e.g. https://bunkr.cr/a/4SqhQUiz).");
                return new EmptyResult();
            }

            int retryCount = 0;
            int maxRetries = Site == "reddit.com" ? 200000 : 20;
            bool keepSearching = true;

            while (keepSearching && !clientDisconnectedToken.IsCancellationRequested)
            {
                string scope = string.IsNullOrWhiteSpace(SearchUser) ? "Global" : $"User_{SearchUser}";
                if (ServiceType != "all") scope += $"_{ServiceType}";

                // cum.st filters videos / video length on the server, so those filters change
                // what a page holds and have to be part of its cache key.
                if (IsCumstSite(Site))
                {
                    if (OnlyVideos) scope += "_videos";
                    if (EnableVideoLengthFilter) scope += $"_len{MinVideoLength}-{MaxVideoLength}";
                }

                // SearchUser can now be a URL or contain slashes – keep the filename legal.
                foreach (char bad in Path.GetInvalidFileNameChars()) scope = scope.Replace(bad, '_');
                scope = scope.Replace('/', '_').Replace(':', '_');

                string cacheFileName = $"Feed_{Site}_{scope}_Offset{Offset}.json";
                string cachePath = Path.Combine(cacheFolder, cacheFileName);

                List<ExternalPost> rawPosts = null;

                // Bunkr's signed video links expire after about 2 hours, so its pages are re-read sooner
                TimeSpan postCacheLifetime = IsBunkrSite(Site) ? TimeSpan.FromMinutes(90) : TimeSpan.FromDays(1);

                if (System.IO.File.Exists(cachePath) && System.IO.File.GetLastWriteTime(cachePath) > DateTime.Now - postCacheLifetime)
                {
                    try
                    {
                        await SendEvent("status", $"Checking local cache (Offset {Offset})...");
                        string json = await System.IO.File.ReadAllTextAsync(cachePath, clientDisconnectedToken);
                        rawPosts = JsonSerializer.Deserialize<List<ExternalPost>>(json);

                        if (rawPosts != null)
                        {
                            SearchTriggered = true;

                            // Bridging the JSON cache back to the API pagination token
                            if (Site == "reddit.com" && rawPosts.Any() && !string.IsNullOrEmpty(rawPosts.First().PageAfterToken))
                            {
                                RedditAPI.SetPaginationToken(SearchUser, Offset + 50, rawPosts.First().PageAfterToken);
                            }
                        }
                    }
                    catch { }
                }

                if (rawPosts == null)
                {
                    if (!SearchTriggered) return new EmptyResult();

                    await SendEvent("status", $"Contacting API (Offset {Offset})...");

                    bool coomerFansVideoSearch =
                        IsCoomerFansFamily(Site) &&
                        (OnlyVideos || EnableVideoLengthFilter);
                    if (coomerFansVideoSearch)
                        await SendEvent("status", $"Discovering videos in this {CoomerFansFamilyLabel(Site)} page (up to 20 posts)...");

                    var totalTimeout = TimeSpan.FromMinutes(3);
                    var stopwatch = Stopwatch.StartNew();
                    var fetchTask = FetchFromApi(Site, SearchUser, Offset, message => SendEvent("status", message));
                    var completedFetch = await Task.WhenAny(fetchTask, Task.Delay(totalTimeout, clientDisconnectedToken));

                    if (completedFetch != fetchTask)
                    {
                        if (clientDisconnectedToken.IsCancellationRequested) return new EmptyResult();

                        IsSearchTimeout = true;
                        timeOutType = TimeOutType.StandardTimeout;
                        _logger.LogWarning("Search timed out during API fetch phase.");
                        await SendEvent("error", "Search timed out contacting API.");
                        return new EmptyResult();
                    }
                    else
                    {
                        rawPosts = await fetchTask;

                        if (rawPosts.Count() > 0)
                        {
                            if (rawPosts[0].Id != null &&
                                (rawPosts[0].Id.StartsWith("CoomerFans API Error", StringComparison.OrdinalIgnoreCase) ||
                                 rawPosts[0].Id.StartsWith("OnlyFapHouse API Error", StringComparison.OrdinalIgnoreCase) ||
                                 rawPosts[0].Id.StartsWith("Coomer1 API Error", StringComparison.OrdinalIgnoreCase)))
                            {
                                IsSearchTimeout = true;
                                timeOutType = TimeOutType.ApiIssue;
                                await SendEvent("error", $"CoomerFans could not load this profile ({rawPosts[0].Id}). Try again later.");
                                return new EmptyResult();
                            }

                            if (rawPosts[0].Id != null &&
                                (rawPosts[0].Id.StartsWith("Pawchive Error") || rawPosts[0].Id.StartsWith("LeakedZone Error") || rawPosts[0].Id.StartsWith("Bunkr Error") || rawPosts[0].Id.StartsWith("NotFans Error") || rawPosts[0].Id.StartsWith("BornToBeFuck Error") || rawPosts[0].Id.StartsWith("Cum.st Error")))
                            {
                                IsSearchTimeout = true;
                                timeOutType = TimeOutType.ApiIssue;
                                await SendEvent("error", rawPosts[0].Id);
                                return new EmptyResult();
                            }

                            if (rawPosts[0].Id == "No Results")
                            {
                                IsSearchTimeout = true;
                                timeOutType = TimeOutType.NotFound;
                                await SendEvent("warning", "No posts matched this search and these filters.");
                                return new EmptyResult();
                            }

                            if (rawPosts[0].Id != null && rawPosts[0].Id.Contains("Not Found"))
                            {
                                IsSearchTimeout = true;
                                timeOutType = TimeOutType.NotFound;

                                string hint = IsCoomerFansFamily(Site)
                                    ? $"Creator not found. Check the selected creator or enter their {CoomerFansFamilyLabel(Site)} profile URL or ID/username."
                                    : IsLeakedZoneSite(Site)
                                        ? "Creator not found on LeakedZone. Enter their exact username (as in leakedzone.com/username) or a link to their page."
                                    : IsBunkrSite(Site)
                                        ? "Album not found. Check the album ID or paste the bunkr.cr/a/ link."
                                    : Site.Contains("borntobefuck", StringComparison.OrdinalIgnoreCase)
                                        ? "Channel not found. Enter the channel's name as in its address (borntobefuck.com/@name) or paste the channel URL."
                                        : "User not found. Please check the ID and Service.";

                                await SendEvent("warning", hint);
                                return new EmptyResult();
                            }
                            else if (rawPosts[0].Id != null && rawPosts[0].Id.Contains("End Of Posts"))
                            {
                                if (Site == "reddit.com" && Offset < 10000000)
                                {
                                    Offset += 50;
                                    retryCount++;
                                    await SendEvent("status", $"Reddit pagination gap. Forcing next page (Offset {Offset})...");
                                    continue;
                                }

                                timeOutType = TimeOutType.EndOfPosts;
                                IsSearchTimeout = true;
                                await SendEvent("warning", "Reached the end of available posts.");
                                return new EmptyResult();
                            }
                            else if (rawPosts[0].Id == "Rule34 Not Authed")
                            {
                                IsSearchTimeout = true;
                                timeOutType = TimeOutType.ApiIssue;
                                await SendEvent("error", "API Auth Key not authenticated");
                                return new EmptyResult();
                            }
                            else if (rawPosts[0].Id == "Reddit Not Authed")
                            {
                                IsSearchTimeout = true;
                                timeOutType = TimeOutType.ApiIssue;
                                await SendEvent("error", "Reddit Session Cookie is missing or invalid.");
                                return new EmptyResult();
                            }

                            if (rawPosts != null && rawPosts.Count > 0)
                            {
                                var elapsed = stopwatch.Elapsed;
                                var remaining = totalTimeout - elapsed;

                                if (remaining > TimeSpan.Zero)
                                {
                                    int discoveredVideos = rawPosts.Count(p => p.HasVideo);
                                    await SendEvent("status", coomerFansVideoSearch
                                        ? $"Discovered {discoveredVideos} video post{(discoveredVideos == 1 ? "" : "s")}. Enriching metadata..."
                                        : $"Found {rawPosts.Count} raw posts. Enriching metadata...");
                                    var enrichTask = EnrichWithVideoDurations(rawPosts, (msg) => SendEvent("status", msg));
                                    var completedEnrich = await Task.WhenAny(enrichTask, Task.Delay(remaining, clientDisconnectedToken));

                                    if (completedEnrich != enrichTask)
                                    {
                                        if (clientDisconnectedToken.IsCancellationRequested) return new EmptyResult();

                                        IsSearchTimeout = true;
                                        _logger.LogWarning("Search timed out during Video Enrichment phase.");
                                        await SendEvent("warning", "Timeout during enrichment. Some metadata may be missing.");
                                    }
                                }
                                else
                                {
                                    IsSearchTimeout = true;
                                }

                                if (!IsSearchTimeout && !clientDisconnectedToken.IsCancellationRequested)
                                {
                                    string json = JsonSerializer.Serialize(rawPosts, new JsonSerializerOptions { WriteIndented = true });
                                    await System.IO.File.WriteAllTextAsync(cachePath, json, clientDisconnectedToken);
                                }
                            }
                        }
                        else
                        {
                            IsSearchTimeout = true;
                            timeOutType = TimeOutType.ApiIssue;
                            await SendEvent("error", "API returned unknown or empty data.");
                            return new EmptyResult();
                        }
                    }
                }
                else
                {
                    bool coomerFansVideoSearch =
                        IsCoomerFansFamily(Site) &&
                        (OnlyVideos || EnableVideoLengthFilter);
                    int discoveredVideos = rawPosts.Count(p => p.HasVideo);

                    await SendEvent("status", coomerFansVideoSearch
                        ? $"Discovered {discoveredVideos} video post{(discoveredVideos == 1 ? "" : "s")} in cached results. Processing..."
                        : $"Found {rawPosts.Count} Cached Posts. Processing...");

                    var postsNeedingDuration = rawPosts.Where(p => p.HasVideo && p.VideoDuration == 0 && !PawchiveAPI.IsPawchiveUrl(p.FirstVideoUrl) && !LeakedZoneAPI.IsLeakedZoneUrl(p.FirstVideoUrl)).ToList();
                    if (postsNeedingDuration.Any())
                    {
                        await SendEvent("status", $"Enriching {postsNeedingDuration.Count} cached video items...");
                        var enrichTask = EnrichWithVideoDurations(postsNeedingDuration, (msg) => SendEvent("status", msg));
                        var completed = await Task.WhenAny(enrichTask, Task.Delay(TimeSpan.FromMinutes(3), clientDisconnectedToken));

                        if (completed != enrichTask)
                        {
                            if (clientDisconnectedToken.IsCancellationRequested) return new EmptyResult();
                            IsSearchTimeout = true;
                        }

                        if (!IsSearchTimeout && !clientDisconnectedToken.IsCancellationRequested)
                        {
                            string json = JsonSerializer.Serialize(rawPosts, new JsonSerializerOptions { WriteIndented = true });
                            await System.IO.File.WriteAllTextAsync(cachePath, json, clientDisconnectedToken);
                        }
                    }
                }

                if (rawPosts == null) rawPosts = new List<ExternalPost>();

                var filtered = rawPosts.AsEnumerable();

                if (OnlyVideos) filtered = filtered.Where(p => p.HasVideo);

                bool shouldRetry = false;

                if (OnlyVideos && filtered.Count() == 0)
                {
                    Offset += 50;
                    retryCount++;

                    if (retryCount < maxRetries)
                    {
                        shouldRetry = true;
                        await SendEvent("status", $"Page contained no videos. Scanning next page (Attempt {retryCount}/{maxRetries})...");
                    }
                    else
                    {
                        await SendEvent("warning", $"Scanned {maxRetries} pages without finding a video. Stopping search.");
                        return new EmptyResult();
                    }
                }

                if (!shouldRetry)
                {
                    keepSearching = false;

                    if (MinAttachments > 0) filtered = filtered.Where(p => p.AttachmentCount >= MinAttachments);

                    if (EnableVideoLengthFilter)
                    {
                        filtered = filtered.Where(p =>
                         !p.HasVideo ||
                         PawchiveAPI.IsPawchiveUrl(p.FirstVideoUrl) || // length is never read for Pawchive
                         (LeakedZoneAPI.IsLeakedZoneUrl(p.FirstVideoUrl) && p.VideoDuration == 0) || // card showed no length
                         (p.VideoDuration >= MinVideoLength && p.VideoDuration <= MaxVideoLength)
                        );
                    }

                    Posts = filtered.ToList();
                }
            }

            if (clientDisconnectedToken.IsCancellationRequested) return new EmptyResult();

            int postCurrentPage = (Offset / PageSize) + 1;
            int postTotalPages = TotalPagesHint > 0 ? TotalPagesHint : -1;
            bool postHasMore = postTotalPages > 0
                ? postCurrentPage < postTotalPages
                : (Posts != null && Posts.Count > 0);

            await SendPaginationMeta(Offset, -1, postTotalPages, postHasMore, !TotalPagesExact);

            await SendEvent("status", "Rendering results...");

            string html = await RenderPartialToStringAsync("_PostGrid", this);
            await SendEvent("htmlGrid", html);

            // --- VIDEO PREVIEW GENERATION TRIGGER ---
            if (GeneratePreviews == true && !clientDisconnectedToken.IsCancellationRequested)
            {
                // Pawchive limits its file servers to 1 request a second, so no FFmpeg previews there.
                // LeakedZone streams are signed HLS playlists that only a real browser can open, so none there either.
                var videoPostsToPreview = Posts?.Where(p => p.HasVideo && !PawchiveAPI.IsPawchiveUrl(p.FirstVideoUrl) && !LeakedZoneAPI.IsLeakedZoneUrl(p.FirstVideoUrl)).ToList() ?? new List<ExternalPost>();
                if (videoPostsToPreview.Any())
                {
                    string previewDir = Path.Combine(cacheFolder, "Previews");
                    if (!Directory.Exists(previewDir)) Directory.CreateDirectory(previewDir);

                    // Pass the cancellation token to kill orphaned tasks
                    await GenerateVideoPreviewsAsync(videoPostsToPreview, async (t, p) => await SendEvent(t, p), previewDir, clientDisconnectedToken);
                }
            }

            if (!clientDisconnectedToken.IsCancellationRequested)
            {
                await SendEvent("complete", "Search completed successfully.");
            }

            return new EmptyResult();
        }

        // --- Incremental artist crawl helpers ---

        /// <summary>
        /// Sites that run the coomerfans engine (scraped HTML, no JSON API):
        /// coomerfans.com, onlyfaphouse.com and coomer1.com. Each has its own API class.
        /// Note coomer1.com contains "coomer", so check this before the coomer.st branch.
        /// </summary>
        private static bool IsCoomerFansFamily(string site) =>
            site != null &&
            (site.Contains("coomerfans", StringComparison.OrdinalIgnoreCase) ||
             site.Contains("onlyfaphouse", StringComparison.OrdinalIgnoreCase) ||
             site.Contains("coomer1", StringComparison.OrdinalIgnoreCase));

        private static string CoomerFansFamilyLabel(string site) =>
            site != null && site.Contains("onlyfaphouse", StringComparison.OrdinalIgnoreCase) ? "OnlyFapHouse"
            : site != null && site.Contains("coomer1", StringComparison.OrdinalIgnoreCase) ? "Coomer1"
            : "CoomerFans";

        /// <summary>Referer domain for media on these sites (they need no cookie), or null.</summary>
        private static string CoomerFansFamilyDomain(string url) =>
            OnlyFapHouseAPI.IsOnlyFapHouseUrl(url) ? "onlyfaphouse.com"
            : Coomer1API.IsCoomer1Url(url) ? "coomer1.com"
            : null;

        private static bool SupportsIncrementalCrawl(string site) => IsCoomerFansFamily(site) || IsLeakedZoneSite(site) || IsBunkrSite(site) ||
            (site != null && site.Contains("borntobefuck")) || IsCumstSite(site);

        private static bool IsLeakedZoneSite(string site) => site != null && site.Contains("leakedzone", StringComparison.OrdinalIgnoreCase);

        // Bunkr albums are listed on balbums.st, so either name selects the Bunkr lookup
        private static bool IsBunkrSite(string site) =>
            site != null && (site.Contains("bunkr", StringComparison.OrdinalIgnoreCase) || site.Contains("balbums", StringComparison.OrdinalIgnoreCase));

        private static bool IsCumstSite(string site) => string.Equals(site, CumstAPI.Domain, StringComparison.OrdinalIgnoreCase);

        private CreatorCrawlState LoadCrawlState(string path)
        {
            try
            {
                if (!System.IO.File.Exists(path)) return null;
                string json = System.IO.File.ReadAllText(path);
                return JsonSerializer.Deserialize<CreatorCrawlState>(json);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to read creator crawl state: {ex.Message}");
                return null;
            }
        }

        private async Task SaveCrawlStateAsync(string path, CreatorCrawlState state, CancellationToken token)
        {
            if (state == null) return;

            try
            {
                string json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
                await System.IO.File.WriteAllTextAsync(path, json, token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to write creator crawl state: {ex.Message}");
            }
        }

        private async Task WaitUntilMemorySafeAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var gcInfo = GC.GetGCMemoryInfo();
                // Ensure we don't divide by zero if OS reporting is odd
                if (gcInfo.TotalAvailableMemoryBytes > 0)
                {
                    double memoryLoad = (double)gcInfo.MemoryLoadBytes / gcInfo.TotalAvailableMemoryBytes;
                    if (memoryLoad < 0.90)
                    {
                        break;
                    }
                    _logger.LogWarning($"System memory above 90% ({memoryLoad:P2}). Pausing preview generation queue...");
                }
                else
                {
                    // Fallback to break out if the OS fails to report total bounds
                    break;
                }

                try
                {
                    await Task.Delay(2000, cancellationToken); // Wait before trying again, respects cancellation
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
        }

        private async Task GenerateVideoPreviewsAsync(List<ExternalPost> videoPosts, Func<string, string, Task> sendEvent, string previewDir, CancellationToken cancellationToken)
        {
            // Base the threads off settings, defaulting to 5. Prevent excessive concurrent FFmpeg operations.
            int threadCount = Math.Max(1, DOWNLOADERThreads > 0 ? DOWNLOADERThreads : 5);
            var semaphore = new SemaphoreSlim(threadCount);

            int total = videoPosts.Count;
            int completed = 0;

            _logger.LogInformation($"Starting preview generation for {total} videos using {threadCount} threads.");
            await sendEvent("status", $"Generating {total} video previews...");

            var tasks = videoPosts.Select(async post =>
            {
                string previewPath = string.Empty;

                try
                {
                    // Dynamic Check: Will pause queueing if system memory is > 90%
                    await WaitUntilMemorySafeAsync(cancellationToken);

                    await semaphore.WaitAsync(cancellationToken);

                    string videoUrl = post.FirstVideoUrl ?? post.ThumbnailUrl;
                    if (string.IsNullOrEmpty(videoUrl)) return;

                    if (videoUrl.Contains("redgifs.com"))
                    {
                        var res = await SharedScraperLogic.ResolveRedGifsUrlWithDurationAsync(videoUrl, cancellationToken);
                        if (!string.IsNullOrEmpty(res.Url)) videoUrl = res.Url;
                    }

                    using var sha = SHA256.Create();
                    var hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(videoUrl)));
                    previewPath = Path.Combine(previewDir, $"{hash}.mp4");
                    string relativePreviewUrl = $"/ExternalIntegrationCache/Previews/{hash}.mp4";

                    if (!System.IO.File.Exists(previewPath))
                    {
                        EnforceCacheLimit(previewDir, 50);

                        string coomerFansFamilyDomain = CoomerFansFamilyDomain(videoUrl);
                        string domain = coomerFansFamilyDomain ?? (CumstAPI.IsCumstUrl(videoUrl) ? CumstAPI.Domain : BunkrAPI.IsBunkrUrl(videoUrl) ? "bunkr.cr" : videoUrl.Contains("kemono") ? "kemono.cr" : videoUrl.Contains("coomerfans") ? "coomerfans.com" : videoUrl.Contains("coomer") ? "coomer.st" : videoUrl.Contains("rule34") ? "rule34.xxx" : NotFansAPI.IsNotFansUrl(videoUrl) ? NotFansAPI.Domain : "reddit.com");
                        string cookie = coomerFansFamilyDomain != null ? "" : (videoUrl.Contains("kemono") ? _kemonoSession : videoUrl.Contains("coomer") ? _coomerSession : videoUrl.Contains("reddit.com") ? _redditCookie : "");

                        string headers = $"User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36\r\n";
                        if (videoUrl.Contains("rule34")) headers += "Referer: https://rule34.xxx/\r\n";
                        else if (videoUrl.Contains("reddit.com") || videoUrl.Contains("v.redd.it") || videoUrl.Contains("redgifs.com")) headers += $"Referer: https://www.reddit.com/\r\nCookie: reddit_session={_redditCookie}\r\n";
                        else headers += $"Referer: https://{domain}/\r\nCookie: session={cookie}\r\n";
                        if (BornToBeFuckAPI.IsBornToBeFuckUrl(videoUrl)) headers = BornToBeFuckAPI.MediaHeaders;

                        double duration = post.VideoDuration;
                        if (duration <= 0) duration = await GetVideoDuration(videoUrl, headers);
                        if (duration <= 0) duration = 5;

                        // Memory & Speed Fix: Cap the maximum range we seek into to the first 30 seconds
                        double effectiveDuration = Math.Min(duration, 30.0);

                        var sb = new StringBuilder();
                        if (effectiveDuration > 10)
                        {
                            int t1 = (int)(effectiveDuration * 0.10);
                            int t2 = (int)(effectiveDuration * 0.40);
                            int t3 = (int)(effectiveDuration * 0.70);

                            sb.Append($"-y -headers \"{headers}\" ");
                            // Lowered -t from 3 to 2 to process faster and use less RAM
                            sb.Append($"-ss {t1} -t 2 -i \"{videoUrl}\" ");
                            sb.Append($"-ss {t2} -t 2 -i \"{videoUrl}\" ");
                            sb.Append($"-ss {t3} -t 2 -i \"{videoUrl}\" ");
                            sb.Append("-filter_complex \"[0:v][1:v][2:v]concat=n=3:v=1:a=0,scale=320:-2[v]\" ");
                            // Reduced quality (-crf 32) and added -threads 1 to cap CPU usage per process
                            sb.Append($"-map \"[v]\" -c:v libx264 -preset ultrafast -crf 32 -threads 1 -an \"{previewPath}\"");
                        }
                        else
                        {
                            sb.Append($"-y -headers \"{headers}\" -i \"{videoUrl}\" ");
                            sb.Append($"-vf \"scale=320:-2\" -c:v libx264 -preset ultrafast -crf 32 -threads 1 -an \"{previewPath}\"");
                        }

                        _logger.LogInformation($"[Preview] Generating preview for {post.Id} ({videoUrl})...");

                        // Execute FFmpeg, passing the cancellation token
                        await RunFfmpeg(sb.ToString(), cancellationToken);

                        _logger.LogInformation($"[Preview] Successfully generated preview for {post.Id}.");
                    }
                    else
                    {
                        _logger.LogInformation($"[Preview] Cached preview found for {post.Id}.");
                    }

                    if (System.IO.File.Exists(previewPath))
                    {
                        post.PreviewUrl = relativePreviewUrl;
                        await sendEvent("previewReady", JsonSerializer.Serialize(new { postId = post.Id, previewUrl = relativePreviewUrl }));
                    }
                }
                catch (OperationCanceledException)
                {
                    _logger.LogWarning($"[Preview] Generation canceled by user for {post.Id}. Deleting incomplete file...");
                    // Delete the partially generated .mp4 file to prevent corruption issues later
                    if (!string.IsNullOrEmpty(previewPath) && System.IO.File.Exists(previewPath))
                    {
                        try { System.IO.File.Delete(previewPath); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError($"[Preview] Failed for {post.Id}: {ex.Message}");
                }
                finally
                {
                    var c = Interlocked.Increment(ref completed);
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogInformation($"[Preview] Progress: {c}/{total} completed.");
                        await sendEvent("status", $"Generating video previews ({c}/{total})...");
                    }

                    semaphore.Release();
                }
            });

            try
            {
                await Task.WhenAll(tasks);
                _logger.LogInformation($"Finished preview generation for {total} videos.");
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation($"Preview generation tasks were canceled globally.");
            }
        }

        private void EnforceCacheLimit(string directory, int maxFiles)
        {
            lock (_previewCacheLock)
            {
                var dirInfo = new DirectoryInfo(directory);
                if (!dirInfo.Exists) return;

                var files = dirInfo.GetFiles("*.mp4").OrderBy(f => f.CreationTimeUtc).ToList();
                if (files.Count >= maxFiles)
                {
                    int toRemove = files.Count - maxFiles + 1;
                    for (int i = 0; i < toRemove; i++)
                    {
                        try { files[i].Delete(); } catch { }
                    }
                }
            }
        }

        private async Task RunFfmpeg(string args, CancellationToken cancellationToken)
        {
            var p = Process.Start(new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = args,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true
            });

            // Register a callback to kill the specific FFmpeg process if the user navigates away
            await using (cancellationToken.Register(() =>
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill(true); // Forcefully close ffmpeg and any child processes
                    }
                }
                catch { /* Ignore errors if process already died */ }
            }))
            {
                await p.WaitForExitAsync(cancellationToken);
            }
        }

        private async Task<string> RenderPartialToStringAsync(string viewName, object model)
        {
            var actionContext = new ActionContext(HttpContext, RouteData, PageContext.ActionDescriptor);

            using (var sw = new StringWriter())
            {
                var viewResult = _viewEngine.FindView(actionContext, viewName, false);
                if (viewResult.View == null) return string.Empty;

                var viewDictionary = new ViewDataDictionary(new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(), new Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary())
                {
                    Model = model
                };

                var viewContext = new ViewContext(
                   actionContext,
                   viewResult.View,
                   viewDictionary,
                   new TempDataDictionary(actionContext.HttpContext, _tempDataProvider),
                   sw,
                   new HtmlHelperOptions()
                );

                await viewResult.View.RenderAsync(viewContext);
                return sw.ToString();
            }
        }

        private async Task EnrichWithVideoDurations(List<ExternalPost> posts, Func<string, Task> progressCallback = null)
        {
            var videoPosts = posts.Where(p => p.HasVideo && p.VideoDuration == 0 && !PawchiveAPI.IsPawchiveUrl(p.FirstVideoUrl) && !LeakedZoneAPI.IsLeakedZoneUrl(p.FirstVideoUrl) && (!string.IsNullOrEmpty(p.FirstVideoUrl) || !string.IsNullOrEmpty(p.ThumbnailUrl))).ToList();

            if (!videoPosts.Any()) return;

            _logger.LogInformation($"Enriching {videoPosts.Count} video posts with duration data...");

            if (progressCallback != null)
                await progressCallback($"Found {videoPosts.Count} posts with videos. Processing...");

            int total = videoPosts.Count;
            int processed = 0;

            var tasks = videoPosts.Select(async post =>
            {
                try
                {
                    string videoUrl = !string.IsNullOrEmpty(post.FirstVideoUrl) ? post.FirstVideoUrl : post.ThumbnailUrl;

                    if (videoUrl.Contains("redgifs.com"))
                    {
                        var redGifsData = await SharedScraperLogic.ResolveRedGifsUrlWithDurationAsync(videoUrl, CancellationToken.None);
                        post.VideoDuration = redGifsData.Duration;
                        return;
                    }

                    if (_durationCache.TryGetValue(videoUrl, out double cachedDuration))
                    {
                        post.VideoDuration = cachedDuration;
                    }
                    else
                    {
                        string coomerFansFamilyDomain = CoomerFansFamilyDomain(videoUrl);
                        string domain = coomerFansFamilyDomain ?? (CumstAPI.IsCumstUrl(videoUrl) ? CumstAPI.Domain : BunkrAPI.IsBunkrUrl(videoUrl) ? "bunkr.cr" : videoUrl.Contains("kemono") ? "kemono.cr" : videoUrl.Contains("coomerfans") ? "coomerfans.com" : videoUrl.Contains("coomer") ? "coomer.st" : NotFansAPI.IsNotFansUrl(videoUrl) ? NotFansAPI.Domain : "rule34.xxx");
                        string cookie = coomerFansFamilyDomain != null ? "" : (videoUrl.Contains("kemono") ? _kemonoSession : videoUrl.Contains("coomer") ? _coomerSession : "");
                        string headers = videoUrl.Contains("rule34")
                         ? "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36\r\nReferer: https://rule34.xxx/\r\n"
                         : $"User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36\r\nReferer: https://{domain}/\r\nCookie: session={cookie}";
                        if (BornToBeFuckAPI.IsBornToBeFuckUrl(videoUrl)) headers = BornToBeFuckAPI.MediaHeaders;

                        double duration = await GetVideoDuration(videoUrl, headers);
                        post.VideoDuration = duration;
                        _durationCache.TryAdd(videoUrl, duration);
                    }

                    Interlocked.Increment(ref processed);
                    if (processed % 5 == 0 && progressCallback != null)
                    {
                        _ = progressCallback($"Processed video {processed}/{total}...");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Failed to get duration for post {post.Id}: {ex.Message}");
                    post.VideoDuration = 0;
                }
            });

            await Task.WhenAll(tasks);
        }

        private async Task<List<ExternalPost>> FetchFromApi(
            string site, string user, int offset, Func<string, Task> reportStatus)
        {
            try
            {
                TotalPagesHint = -1;
                TotalPagesExact = false;

                if (IsLeakedZoneSite(site))
                {
                    var leakedZoneApi = new LeakedZoneAPI(_leakedZoneLogger);
                    var results = await leakedZoneApi.FetchPostsAsync(ServiceType, user, offset);
                    TotalPagesHint = leakedZoneApi.LastKnownPageCount;
                    TotalPagesExact = leakedZoneApi.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else if (IsBunkrSite(site))
                {
                    var bunkrApi = new BunkrAPI(_bunkrLogger);
                    var results = await bunkrApi.FetchPostsAsync(user, offset);
                    TotalPagesHint = bunkrApi.LastKnownPageCount;
                    TotalPagesExact = bunkrApi.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("notfans"))
                {
                    // NotFans is a plain video search: "user" is the search text, ServiceType is the sort order
                    var notFansApi = new NotFansAPI(_notFansLogger);
                    var results = await notFansApi.FetchPostsAsync(user, ServiceType, offset);
                    TotalPagesHint = notFansApi.LastKnownPageCount;
                    TotalPagesExact = notFansApi.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else if (IsCumstSite(site))
                {
                    var cumstApi = new CumstAPI(_cumstLogger);
                    var results = await cumstApi.FetchPostsAsync(
                        ServiceType, user, offset,
                        onlyVideos: OnlyVideos,
                        minDurationSec: EnableVideoLengthFilter ? MinVideoLength : null,
                        maxDurationSec: EnableVideoLengthFilter && MaxVideoLength < 10000 ? MaxVideoLength : null); // 10000 = slider max, i.e. no limit
                    TotalPagesHint = cumstApi.LastKnownPageCount;
                    TotalPagesExact = cumstApi.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("pawchive"))
                {
                    var pawchiveApi = new PawchiveAPI(_pawchiveLogger, _pawchiveSession);
                    var results = await pawchiveApi.FetchPostsAsync(ServiceType, user, offset);
                    TotalPagesHint = pawchiveApi.LastKnownPageCount;
                    TotalPagesExact = pawchiveApi.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("borntobefuck"))
                {
                    var bornToBeFuckApi = new BornToBeFuckAPI(_bornToBeFuckLogger);
                    var results = await bornToBeFuckApi.FetchPostsAsync(ServiceType, user, offset);
                    TotalPagesHint = bornToBeFuckApi.LastKnownPageCount;
                    TotalPagesExact = bornToBeFuckApi.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("kemono"))
                {
                    var kemonoApi = new KemonoAPI(_kemonoLogger, _kemonoSession);
                    var results = await kemonoApi.FetchPostsAsync(ServiceType, user, offset);
                    TotalPagesHint = kemonoApi.LastKnownPageCount;
                    TotalPagesExact = kemonoApi.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("coomerfans"))
                {
                    var coomerFansApi = new CoomerFansAPI(_coomerFansLogger);
                    var results = await coomerFansApi.FetchPostsAsync(
                        ServiceType, user, offset, OnlyVideos || EnableVideoLengthFilter);

                    // The creator page tells us how many pages exist – feed that to the UI.
                    TotalPagesHint = coomerFansApi.LastKnownPageCount;
                    TotalPagesExact = false;

                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("onlyfaphouse"))
                {
                    var onlyFapHouseApi = new OnlyFapHouseAPI(_onlyFapHouseLogger);
                    var results = await onlyFapHouseApi.FetchPostsAsync(
                        ServiceType, user, offset, OnlyVideos || EnableVideoLengthFilter);

                    TotalPagesHint = onlyFapHouseApi.LastKnownPageCount;
                    TotalPagesExact = onlyFapHouseApi.LastPageCountIsExact;

                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("coomer1"))
                {
                    // Must stay ahead of the generic "coomer" (coomer.st) branch below.
                    var coomer1Api = new Coomer1API(_coomer1Logger);
                    var results = await coomer1Api.FetchPostsAsync(
                        ServiceType, user, offset, OnlyVideos || EnableVideoLengthFilter);

                    TotalPagesHint = coomer1Api.LastKnownPageCount;
                    TotalPagesExact = coomer1Api.LastPageCountIsExact;

                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("coomer"))
                {
                    var coomerApi = new CoomerAPI(_coomerLogger, _coomerSession);
                    var results = await coomerApi.FetchPostsAsync(ServiceType, user, offset);
                    TotalPagesHint = coomerApi.LastKnownPageCount;
                    TotalPagesExact = coomerApi.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("rule34"))
                {
                    var rule34Api = new Rule34API(_rule34Logger, _rule34UserId, _rule34ApiKey);
                    var results = await rule34Api.FetchPostsAsync(user, offset);
                    TotalPagesHint = rule34Api.LastKnownPageCount;
                    TotalPagesExact = rule34Api.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else if (site.Contains("reddit.com"))
                {
                    var redditApi = new RedditAPI(_redditLogger, _redditCookie);
                    var results = await redditApi.FetchPostsAsync(user, offset);
                    TotalPagesHint = redditApi.LastKnownPageCount;
                    TotalPagesExact = redditApi.LastPageCountIsExact;
                    return ConvertToExternalPosts(results);
                }
                else
                {
                    _logger.LogWarning($"Unknown site: {site}");
                    return new List<ExternalPost>();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error fetching from API: {ex.Message}");
                return new List<ExternalPost>();
            }
        }

        /// <summary>
        /// First crawl of a site's creator listing. Returns the resume bookmark so the
        /// caller can top the cache up later instead of indexing everything now.
        /// </summary>
        private async Task<(List<ExternalCreator> creators, string nextUrl, int pagesCrawled)> FetchCreatorsFromApi(
            string site, Func<string, Task> reportStatus)
        {
            try
            {
                if (IsLeakedZoneSite(site))
                {
                    // 10 pages (300 most-viewed creators) now; the rest is crawled as you page further.
                    var leakedZoneApi = new LeakedZoneAPI(_leakedZoneLogger);
                    var crawl = await leakedZoneApi.CrawlCreatorsAsync(null, ExtendBatchPages);
                    return (ConvertToExternalCreators(crawl.Creators, LeakedZoneAPI.Domain), crawl.NextUrl, crawl.PagesCrawled);
                }
                else if (IsBunkrSite(site))
                {
                    var bunkrApi = new BunkrAPI(_bunkrLogger);
                    var crawl = await bunkrApi.CrawlCreatorsAsync();
                    return (ConvertToExternalCreators(crawl.Creators), crawl.NextUrl, crawl.PagesCrawled);
                }
                else if (IsCumstSite(site))
                {
                    var cumstApi = new CumstAPI(_cumstLogger);
                    var crawl = await cumstApi.CrawlCreatorsAsync();
                    return (ConvertToExternalCreators(crawl.Creators, CumstAPI.Domain), crawl.NextUrl, crawl.PagesCrawled);
                }
                else if (site.Contains("pawchive"))
                {
                    var pawchiveApi = new PawchiveAPI(_pawchiveLogger, _pawchiveSession);
                    var results = await pawchiveApi.FetchCreatorsAsync();
                    return (ConvertToExternalCreators(results, "pawchive.pw"), null, 0);
                }
                else if (site.Contains("borntobefuck"))
                {
                    var bornToBeFuckApi = new BornToBeFuckAPI(_bornToBeFuckLogger);
                    var crawl = await bornToBeFuckApi.CrawlCreatorsAsync();
                    return (ConvertToExternalCreators(crawl.Creators), crawl.NextUrl, crawl.PagesCrawled);
                }
                else if (site.Contains("kemono"))
                {
                    var kemonoApi = new KemonoAPI(_kemonoLogger, _kemonoSession);
                    var results = await kemonoApi.FetchCreatorsAsync();
                    return (ConvertToExternalCreators(results, "kemono.cr"), null, 0);
                }
                else if (site.Contains("coomerfans"))
                {
                    var coomerFansApi = new CoomerFansAPI(_coomerFansLogger);
                    var crawl = await coomerFansApi.CrawlCreatorsAsync();
                    return (ConvertToExternalCreators(crawl.Creators, "coomerfans.com"), crawl.NextUrl, crawl.PagesCrawled);
                }
                else if (site.Contains("onlyfaphouse"))
                {
                    var onlyFapHouseApi = new OnlyFapHouseAPI(_onlyFapHouseLogger);
                    var crawl = await onlyFapHouseApi.CrawlCreatorsAsync();
                    return (ConvertToExternalCreators(crawl.Creators), crawl.NextUrl, crawl.PagesCrawled);
                }
                else if (site.Contains("coomer1"))
                {
                    var coomer1Api = new Coomer1API(_coomer1Logger);
                    var crawl = await coomer1Api.CrawlCreatorsAsync();
                    return (ConvertToExternalCreators(crawl.Creators), crawl.NextUrl, crawl.PagesCrawled);
                }
                else if (site.Contains("coomer"))
                {
                    var coomerApi = new CoomerAPI(_coomerLogger, _coomerSession);
                    var results = await coomerApi.FetchCreatorsAsync();
                    return (ConvertToExternalCreators(results, "coomer.st"), null, 0);
                }
                else if (site.Contains("rule34") || site.Contains("reddit.com") || site.Contains("notfans"))
                {
                    return (new List<ExternalCreator>(), null, 0);
                }
                else
                {
                    _logger.LogWarning($"Unknown site: {site}");
                    return (new List<ExternalCreator>(), null, 0);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error fetching creators from API: {ex.Message}");
                return (new List<ExternalCreator>(), null, 0);
            }
        }

        /// <summary>
        /// Continues a previous crawl from its bookmark. Only coomerfans, leakedzone, Bunkr (balbums), borntobefuck and cum.st support this.
        /// </summary>
        private async Task<(List<ExternalCreator> creators, string nextUrl, int pagesCrawled)> CrawlMoreCreatorsFromApi(
            string site, string resumeUrl, int maxPages, Func<string, Task> reportStatus)
        {
            try
            {
                if (site.Contains("coomerfans"))
                {
                    var coomerFansApi = new CoomerFansAPI(_coomerFansLogger);
                    var crawl = await coomerFansApi.CrawlCreatorsAsync(resumeUrl, maxPages);
                    return (ConvertToExternalCreators(crawl.Creators, "coomerfans.com"), crawl.NextUrl, crawl.PagesCrawled);
                }
                else if (IsLeakedZoneSite(site))
                {
                    var leakedZoneApi = new LeakedZoneAPI(_leakedZoneLogger);
                    var crawl = await leakedZoneApi.CrawlCreatorsAsync(resumeUrl, maxPages);
                    return (ConvertToExternalCreators(crawl.Creators, LeakedZoneAPI.Domain), crawl.NextUrl, crawl.PagesCrawled);
                }

                if (IsBunkrSite(site))
                {
                    var bunkrApi = new BunkrAPI(_bunkrLogger);
                    var crawl = await bunkrApi.CrawlCreatorsAsync(resumeUrl, maxPages);
                    return (ConvertToExternalCreators(crawl.Creators), crawl.NextUrl, crawl.PagesCrawled);
                }

                if (site.Contains("onlyfaphouse"))
                {
                    var onlyFapHouseApi = new OnlyFapHouseAPI(_onlyFapHouseLogger);
                    var crawl = await onlyFapHouseApi.CrawlCreatorsAsync(resumeUrl, maxPages);
                    return (ConvertToExternalCreators(crawl.Creators), crawl.NextUrl, crawl.PagesCrawled);
                }
                if (site.Contains("coomer1"))
                {
                    var coomer1Api = new Coomer1API(_coomer1Logger);
                    var crawl = await coomer1Api.CrawlCreatorsAsync(resumeUrl, maxPages);
                    return (ConvertToExternalCreators(crawl.Creators), crawl.NextUrl, crawl.PagesCrawled);
                }

                if (site.Contains("borntobefuck"))
                {
                    var bornToBeFuckApi = new BornToBeFuckAPI(_bornToBeFuckLogger);
                    var crawl = await bornToBeFuckApi.CrawlCreatorsAsync(resumeUrl, maxPages);
                    return (ConvertToExternalCreators(crawl.Creators), crawl.NextUrl, crawl.PagesCrawled);
                }

                if (IsCumstSite(site))
                {
                    var cumstApi = new CumstAPI(_cumstLogger);
                    var crawl = await cumstApi.CrawlCreatorsAsync(resumeUrl, maxPages);
                    return (ConvertToExternalCreators(crawl.Creators, CumstAPI.Domain), crawl.NextUrl, crawl.PagesCrawled);
                }

                return (new List<ExternalCreator>(), null, 0);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error extending creator crawl: {ex.Message}");
                return (new List<ExternalCreator>(), resumeUrl, 0);
            }
        }

        /// <summary>
        /// Live text search against the source site, for names that aren't in the
        /// locally cached creator listing. Coomerfans, Bunkr (balbums) and cum.st search the site; leakedzone opens the
        /// creator's profile by exact username (its /search page is behind a Cloudflare check).
        /// </summary>
        private async Task<List<ExternalCreator>> SearchCreatorsFromApi(
            string site, string query, Func<string, Task> reportStatus)
        {
            try
            {
                if (site.Contains("coomerfans"))
                {
                    var coomerFansApi = new CoomerFansAPI(_coomerFansLogger);
                    var results = await coomerFansApi.SearchCreatorsAsync(
                        query, ServiceType == "all" ? null : ServiceType);
                    return ConvertToExternalCreators(results, "coomerfans.com");
                }
                else if (IsLeakedZoneSite(site))
                {
                    var leakedZoneApi = new LeakedZoneAPI(_leakedZoneLogger);
                    var results = await leakedZoneApi.SearchCreatorsAsync(query);
                    return ConvertToExternalCreators(results, LeakedZoneAPI.Domain);
                }

                if (IsBunkrSite(site))
                {
                    var bunkrApi = new BunkrAPI(_bunkrLogger);
                    var results = await bunkrApi.SearchCreatorsAsync(query);
                    return ConvertToExternalCreators(results);
                }

                if (site.Contains("onlyfaphouse"))
                {
                    var onlyFapHouseApi = new OnlyFapHouseAPI(_onlyFapHouseLogger);
                    var results = await onlyFapHouseApi.SearchCreatorsAsync(
                        query, ServiceType == "all" ? null : ServiceType);
                    return ConvertToExternalCreators(results);
                }
                if (site.Contains("coomer1"))
                {
                    var coomer1Api = new Coomer1API(_coomer1Logger);
                    var results = await coomer1Api.SearchCreatorsAsync(
                        query, ServiceType == "all" ? null : ServiceType);
                    return ConvertToExternalCreators(results);
                }

                if (site.Contains("borntobefuck"))
                {
                    var bornToBeFuckApi = new BornToBeFuckAPI(_bornToBeFuckLogger);
                    var results = await bornToBeFuckApi.SearchCreatorsAsync(query);
                    return ConvertToExternalCreators(results);
                }

                if (IsCumstSite(site))
                {
                    var cumstApi = new CumstAPI(_cumstLogger);
                    var results = await cumstApi.SearchCreatorsAsync(
                        query, ServiceType == "all" ? null : ServiceType);
                    return ConvertToExternalCreators(results, CumstAPI.Domain);
                }

                return new List<ExternalCreator>();
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error running live creator search: {ex.Message}");
                return new List<ExternalCreator>();
            }
        }

        private List<ExternalPost> ConvertToExternalPosts(List<LeakedZoneAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = r.VideoDuration // the site shows each video's length on its card
            }).ToList();
        }

        private List<ExternalCreator> ConvertToExternalCreators(List<LeakedZoneAPI.CreatorResult> results, string domain)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited, // total views on the site
                SortIndex = i,
                OriginalUrl = $"https://{domain}/{r.Id}"
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<BunkrAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = 0
            }).ToList();
        }

        // Bunkr albums act as the artists. Favorited carries the album's file count.
        private List<ExternalCreator> ConvertToExternalCreators(List<BunkrAPI.CreatorResult> results)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited,
                SortIndex = i,
                OriginalUrl = $"https://bunkr.cr/a/{r.Id}"
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<BornToBeFuckAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = r.VideoDuration // the site lists every video's length, so no ffprobe needed
            }).ToList();
        }

        // Channels arrive in the site's ranking order (most watched first), so SortIndex = rank
        // and "Popularity" follows the site's own ranking.
        private List<ExternalCreator> ConvertToExternalCreators(List<BornToBeFuckAPI.CreatorResult> results)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited,
                SortIndex = i,
                OriginalUrl = r.OriginalUrl
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<CumstAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = r.VideoDuration // from the API, so no ffprobe pass is needed
            }).ToList();
        }

        private List<ExternalCreator> ConvertToExternalCreators(List<CumstAPI.CreatorResult> results, string domain)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited,
                SortIndex = i,
                OriginalUrl = $"https://{domain}/creators/{r.Service}/{r.Id}"
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<PawchiveAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = 0
            }).ToList();
        }

        private List<ExternalCreator> ConvertToExternalCreators(List<PawchiveAPI.CreatorResult> results, string domain)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited,
                SortIndex = i,
                OriginalUrl = $"https://{domain}/{r.Service}/user/{r.Id}"
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<KemonoAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = 0
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<CoomerFansAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = 0
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<OnlyFapHouseAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = 0
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<Coomer1API.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = 0
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<CoomerAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = 0
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<Rule34API.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = 0
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<NotFansAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = r.VideoDuration // read from the video page, so no ffprobe needed
            }).ToList();
        }

        private List<ExternalPost> ConvertToExternalPosts(List<RedditAPI.PostResult> results)
        {
            return results.Select(r => new ExternalPost
            {
                Id = r.Id,
                Title = r.Title,
                User = r.User,
                Service = r.Service,
                ThumbnailUrl = r.ThumbnailUrl,
                FirstVideoUrl = r.FirstVideoUrl,
                OriginalUrl = r.OriginalUrl,
                AttachmentCount = r.AttachmentCount,
                HasVideo = r.HasVideo,
                Published = r.Published,
                VideoDuration = r.VideoDuration,
                PageAfterToken = r.PageAfterToken
            }).ToList();
        }

        private List<ExternalCreator> ConvertToExternalCreators(List<KemonoAPI.CreatorResult> results, string domain)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited,
                SortIndex = i,
                OriginalUrl = $"https://{domain}/{r.Service}/user/{r.Id}"
            }).ToList();
        }

        private List<ExternalCreator> ConvertToExternalCreators(List<CoomerFansAPI.CreatorResult> results, string domain)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited,
                SortIndex = i,
                OriginalUrl = $"https://{domain}/u/{r.Service}/{r.Id}/{r.Name}"
            }).ToList();
        }

        private List<ExternalCreator> ConvertToExternalCreators(List<OnlyFapHouseAPI.CreatorResult> results)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited,
                SortIndex = i,
                OriginalUrl = OnlyFapHouseAPI.BuildCreatorUrl(r.Service, r.Id, r.Name)
            }).ToList();
        }

        private List<ExternalCreator> ConvertToExternalCreators(List<Coomer1API.CreatorResult> results)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited,
                SortIndex = i,
                OriginalUrl = Coomer1API.BuildCreatorUrl(r.Service, r.Id, r.Name)
            }).ToList();
        }

        private List<ExternalCreator> ConvertToExternalCreators(List<CoomerAPI.CreatorResult> results, string domain)
        {
            return results.Select((r, i) => new ExternalCreator
            {
                Id = r.Id,
                Name = r.Name,
                Service = r.Service,
                ProfileIconUrl = r.ProfileIconUrl,
                Updated = r.Updated,
                Indexed = r.Indexed,
                Favorited = r.Favorited,
                SortIndex = i,
                OriginalUrl = $"https://{domain}/{r.Service}/user/{r.Id}"
            }).ToList();
        }

        public async Task<IActionResult> OnGetVideoDurationAsync(string url)
        {
            if (string.IsNullOrEmpty(url)) return new JsonResult(new { duration = 0 });

            if (url.Contains("redgifs.com/watch/"))
            {
                var redGifsData = await SharedScraperLogic.ResolveRedGifsUrlWithDurationAsync(url, CancellationToken.None);
                if (redGifsData.Duration > 0)
                {
                    return new JsonResult(new { duration = redGifsData.Duration });
                }
            }

            if (!IsVideo(url) || PawchiveAPI.IsPawchiveUrl(url)) return new JsonResult(new { duration = 0 });

            if (_durationCache.TryGetValue(url, out double cachedDuration))
            {
                return new JsonResult(new { duration = cachedDuration });
            }

            try
            {
                string coomerFansFamilyDomain = CoomerFansFamilyDomain(url);
                string domain = coomerFansFamilyDomain ?? (CumstAPI.IsCumstUrl(url) ? CumstAPI.Domain : BunkrAPI.IsBunkrUrl(url) ? "bunkr.cr" : url.Contains("kemono") ? "kemono.cr" : url.Contains("coomerfans") ? "coomerfans.com" : url.Contains("coomer") ? "coomer.st" : "rule34.xxx");
                string cookie = coomerFansFamilyDomain != null ? "" : (url.Contains("kemono") ? _kemonoSession : url.Contains("coomer") ? _coomerSession : "");
                string headers = url.Contains("rule34")
                 ? "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36\r\nReferer: https://rule34.xxx/\r\n"
                 : $"User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36\r\nReferer: https://{domain}/\r\nCookie: session={cookie}";
                if (BornToBeFuckAPI.IsBornToBeFuckUrl(url)) headers = BornToBeFuckAPI.MediaHeaders;

                double duration = await GetVideoDuration(url, headers);

                _durationCache.TryAdd(url, duration);

                return new JsonResult(new { duration });
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error getting video duration: {ex.Message}");
                return new JsonResult(new { duration = 0 });
            }
        }

        public async Task<IActionResult> OnGetProxyImageAsync(string url)
        {
            if (string.IsNullOrEmpty(url)) return NotFound();

            url = System.Web.HttpUtility.HtmlDecode(url);

            if (BunkrAPI.IsBunkrThumbnail(url))
            {
                return await ServeBunkrThumbnailAsync(url);
            }

            if (PawchiveAPI.IsPawchiveUrl(url))
            {
                if (IsVideo(url)) return NotFound(); // no frame grabbing from Pawchive's file servers

                try
                {
                    var image = await PawchiveAPI.FetchImageAsync(url, HttpContext.RequestAborted);
                    if (image == null) return NotFound();
                    return File(image.Value.Data, image.Value.ContentType);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Pawchive image failed: {ex.Message}");
                    return NotFound();
                }
            }

            if (CumstAPI.IsCumstUrl(url) && !IsVideo(url))
            {
                try
                {
                    var image = await CumstAPI.FetchImageAsync(url, _cumstLogger, HttpContext.RequestAborted);
                    if (image == null) return NotFound();
                    return File(image.Value.Data, image.Value.ContentType);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"cum.st image failed: {ex.Message}");
                    return NotFound();
                }
            }

            if (IsVideo(url))
            {
                return await GenerateAndServeVideoFrame(url);
            }

            try
            {
                var handler = new HttpClientHandler
                {
                    UseCookies = false,
                    AutomaticDecompression = DecompressionMethods.All
                };

                using var client = new HttpClient(handler);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Accept.ParseAdd("image/webp,image/apng,image/*,*/*;q=0.8");

                var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning($"Proxy failed to fetch image. Status: {response.StatusCode} URL: {url}");
                    return NotFound();
                }

                var memoryStream = new MemoryStream();
                await response.Content.CopyToAsync(memoryStream);
                memoryStream.Position = 0;

                var contentType = response.Content.Headers.ContentType?.ToString() ?? "image/jpeg";
                return File(memoryStream, contentType);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Proxy Error: {ex.Message}");
                return NotFound();
            }
        }

        /// <summary>
        /// Bunkr's thumbnail host is unreliable (404/502/504, also on bunkr.cr itself).
        /// Try it once, then fall back to the real file on Bunkr's CDN: a frame grab for a
        /// video, the image itself for a picture. Results are cached on disk under the
        /// thumbnail's URL, because the signed CDN link changes every couple of hours.
        /// </summary>
        private async Task<IActionResult> ServeBunkrThumbnailAsync(string url)
        {
            var token = HttpContext.RequestAborted;
            var bunkrApi = new BunkrAPI(_bunkrLogger);

            string thumbDir = Path.Combine(_env.WebRootPath, "VideoThumbnailsCache");
            if (!Directory.Exists(thumbDir)) Directory.CreateDirectory(thumbDir);

            string cacheKey = BunkrAPI.ThumbnailCacheKey(url);
            using (var sha = SHA256.Create())
            {
                string hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(cacheKey)));
                string imagePath = Path.Combine(thumbDir, $"{hash}.img");
                string framePath = Path.Combine(thumbDir, $"{hash}.jpg");

                if (System.IO.File.Exists(framePath)) return File(System.IO.File.OpenRead(framePath), "image/jpeg");
                if (System.IO.File.Exists(imagePath)) return File(System.IO.File.OpenRead(imagePath), "image/jpeg");

                try
                {
                    var thumb = await bunkrApi.FetchThumbnailAsync(url, token);
                    if (thumb != null) return File(thumb.Value.Data, thumb.Value.ContentType);

                    var fallback = await bunkrApi.ResolveThumbnailFallbackAsync(url);
                    if (string.IsNullOrEmpty(fallback.MediaUrl))
                    {
                        _logger.LogWarning($"Bunkr thumbnail and fallback both failed: {url}");
                        return NotFound();
                    }

                    if (fallback.IsVideo || IsVideo(fallback.MediaUrl))
                        return await GenerateAndServeVideoFrame(fallback.MediaUrl, cacheKey);

                    var image = await bunkrApi.FetchCdnImageAsync(fallback.MediaUrl, token);
                    if (image == null) return NotFound();

                    try
                    {
                        await System.IO.File.WriteAllBytesAsync(imagePath, image.Value.Data, token);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning($"Could not cache Bunkr thumbnail: {ex.Message}");
                    }

                    return File(image.Value.Data, image.Value.ContentType);
                }
                catch (OperationCanceledException)
                {
                    return new EmptyResult();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Bunkr thumbnail failed: {ex.Message}");
                    return NotFound();
                }
            }
        }

        private async Task<IActionResult> GenerateAndServeVideoFrame(string videoUrl, string cacheKey = null)
        {
            string thumbDir = Path.Combine(_env.WebRootPath, "VideoThumbnailsCache");
            if (!Directory.Exists(thumbDir)) Directory.CreateDirectory(thumbDir);

            videoUrl = await SharedScraperLogic.ResolveRedGifsUrlAsync(videoUrl, CancellationToken.None);

            using var sha = SHA256.Create();
            var bytes = Encoding.UTF8.GetBytes(cacheKey ?? videoUrl);
            var hash = Convert.ToHexString(sha.ComputeHash(bytes));
            string filePath = Path.Combine(thumbDir, $"{hash}.jpg");

            if (System.IO.File.Exists(filePath))
            {
                return File(System.IO.File.OpenRead(filePath), "image/jpeg");
            }

            await _thumbGenerationLock.WaitAsync();
            try
            {
                if (System.IO.File.Exists(filePath)) return File(System.IO.File.OpenRead(filePath), "image/jpeg");

                string coomerFansFamilyDomain = CoomerFansFamilyDomain(videoUrl);
                string domain = coomerFansFamilyDomain ?? (CumstAPI.IsCumstUrl(videoUrl) ? CumstAPI.Domain : BunkrAPI.IsBunkrUrl(videoUrl) ? "bunkr.cr" : videoUrl.Contains("kemono") ? "kemono.cr" : videoUrl.Contains("coomerfans") ? "coomerfans.com" : videoUrl.Contains("coomer") ? "coomer.st" : videoUrl.Contains("rule34") ? "rule34.xxx" : NotFansAPI.IsNotFansUrl(videoUrl) ? NotFansAPI.Domain : "reddit.com");
                string cookie = coomerFansFamilyDomain != null ? "" : (videoUrl.Contains("kemono") ? _kemonoSession : videoUrl.Contains("coomer") ? _coomerSession : videoUrl.Contains("reddit.com") ? _redditCookie : "");

                string headers = $"User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36\r\n";
                if (videoUrl.Contains("rule34"))
                {
                    headers += "Referer: https://rule34.xxx/\r\n";
                }
                else if (videoUrl.Contains("reddit.com") || videoUrl.Contains("v.redd.it") || videoUrl.Contains("redgifs.com"))
                {
                    headers += $"Referer: https://www.reddit.com/\r\nCookie: reddit_session={_redditCookie}\r\n";
                }
                else
                {
                    headers += $"Referer: https://{domain}/\r\nCookie: session={cookie}\r\n";
                }

                double duration = await GetVideoDuration(videoUrl, headers);

                // Memory Optimization: Restrict max seek for frame grabbing to early video to prevent large chunk downloads.
                double seekTime = Math.Min(duration, 30.0);
                seekTime = (seekTime >= 5.0) ? 5.0 : Math.Max(0, seekTime - 0.5);

                var startInfo = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    // Added -threads 1 for performance stability
                    Arguments = $"-y -headers \"{headers}\" -ss {seekTime} -i \"{videoUrl}\" -vframes 1 -threads 1 -q:v 4 \"{filePath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                // Because this is just a quick frame grab, we pass the RequestAborted token as well so it cancels cleanly if they close the tab
                using var process = new Process { StartInfo = startInfo };
                process.Start();
                await process.WaitForExitAsync(HttpContext.RequestAborted).WaitAsync(TimeSpan.FromSeconds(20));

                if (System.IO.File.Exists(filePath))
                {
                    return File(System.IO.File.OpenRead(filePath), "image/jpeg");
                }
                else
                {
                    return NotFound();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"FFmpeg Error: {ex.Message}");
                return NotFound();
            }
            finally
            {
                _thumbGenerationLock.Release();
            }
        }

        private async Task<double> GetVideoDuration(string url, string headers)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "ffprobe",
                    // Memory Fix: Adding limits to prevent ffprobe from reading indefinitely if it can't find metadata
                    Arguments = $"-v error -analyzeduration 5000000 -probesize 5000000 -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 -headers \"{headers}\" \"{url}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var process = new Process { StartInfo = startInfo };
                StringBuilder output = new StringBuilder();
                process.OutputDataReceived += (s, e) => { if (e.Data != null) output.Append(e.Data); };

                process.Start();
                process.BeginOutputReadLine();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

                if (double.TryParse(output.ToString(), out double duration))
                {
                    return duration;
                }
                return 0;
            }
            catch
            {
                return 0;
            }
        }

        private void LoadConfig()
        {
            try
            {
                if (System.IO.File.Exists(_configPath))
                {
                    var lines = System.IO.File.ReadAllLines(_configPath);
                    foreach (var line in lines)
                    {
                        var trimmed = line.Trim();
                        if (trimmed.StartsWith("COOMER_SESSION=")) _coomerSession = trimmed.Substring(15).Trim();
                        if (trimmed.StartsWith("KEMONO_SESSION=")) _kemonoSession = trimmed.Substring(15).Trim();
                        if (trimmed.StartsWith("Pawchive_SESSION=")) _pawchiveSession = trimmed.Substring(17).Trim();
                        if (trimmed.StartsWith("PHPSESSID=")) _phpssessid = trimmed.Substring(10).Trim();
                        if (trimmed.StartsWith("EPRNS=")) _eprns = trimmed.Substring(6).Trim();
                        if (trimmed.StartsWith("CF_CLEARANCE=")) _cfClearence = trimmed.Substring(13).Trim();
                        if (trimmed.StartsWith("MANGAVIEW_COOKIE=")) _mangaViewCookie = trimmed.Substring(17).Trim();
                        if (trimmed.StartsWith("HENTAI_DUDE_AGENT=")) _hentaiDudeAgent = trimmed.Substring(18).Trim();
                        if (trimmed.StartsWith("RULE34_USER_ID=")) _rule34UserId = trimmed.Substring(15).Trim();
                        if (trimmed.StartsWith("RULE34_API_KEY=")) _rule34ApiKey = trimmed.Substring(15).Trim();
                        if (trimmed.StartsWith("REDDIT_COOKIE=")) _redditCookie = trimmed.Substring(14).Trim();
                        if (trimmed.StartsWith("THREADS="))
                        {
                            if (int.TryParse(trimmed.Substring(8).Trim(), out int t)) DOWNLOADERThreads = t;
                        }
                    }
                }
            }
            catch { }
        }

        private void SaveConfig()
        {
            try
            {
                var lines = new List<string>
                {
                    $"PHPSESSID={_phpssessid}",
                    $"EPRNS={_eprns}",
                    $"COOMER_SESSION={_coomerSession}",
                    $"KEMONO_SESSION={_kemonoSession}", // Fixed typo here (was _kemonoLogger in original code)
                    $"Pawchive_SESSION={_pawchiveSession}",
                    $"THREADS={DOWNLOADERThreads}",
                    $"CF_CLEARANCE={_cfClearence}",
                    $"MANGAVIEW_COOKIE={_mangaViewCookie}",
                    $"HENTAI_DUDE_AGENT={_hentaiDudeAgent}",
                    $"RULE34_USER_ID={_rule34UserId}",
                    $"RULE34_API_KEY={_rule34ApiKey}",
                    $"REDDIT_COOKIE={_redditCookie}",
                    "PATH=/app/wwwroot/Pending"
                };

                var dir = Path.GetDirectoryName(_configPath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                System.IO.File.WriteAllLines(_configPath, lines);
            }
            catch { /* Handle error */ }
        }

        public IActionResult OnPostUpdateSettings()
        {
            SaveConfig();
            return RedirectToPage();
        }

        private bool IsVideo(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            if (path.Contains("redgifs.com") || path.Contains("v.redd.it")) return true;

            string ext = Path.GetExtension(path.Split('?')[0]).ToLower();
            return new[] { ".mp4", ".mkv", ".webm", ".mov", ".m4v", ".gifv", ".m3u8" }.Contains(ext);
        }

        public IActionResult OnPostDownload([FromQuery] string url)
        {
            try
            {
                _logger.LogInformation($"Queueing download for URL: {url}");

                if (!string.IsNullOrWhiteSpace(url))
                {
                    _downloadManager.QueueUrl(url);
                    return new JsonResult(new { success = true, message = $"Queued: {url}" });
                }
                else
                {
                    _logger.LogWarning("Received empty URL for download.");
                    return new JsonResult(new { success = false, message = "URL was empty" });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Download Error: {ex.Message}");
                return new JsonResult(new { success = false, error = ex.Message });
            }
        }
    }
}