// Services/LookupServices/BornToBeFuckAPI.cs
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Siphon.Services.LookupServices
{
    /// <summary>
    /// BornToBeFuck (borntobefuck.com) lookup.
    ///
    /// How the site works (checked against the live site, December 2026):
    ///  - borntobefuck.com redirects to a regional host (uk., eu., us. ...). Every host serves the same data.
    ///  - The whole site sits behind Cloudflare. Pages are server rendered (Laravel).
    ///  - "Artists" are channels: https://host/@{slug}. The channel directory is /channels, 60 per page,
    ///    and ?sort=mostWatched orders it by the site's ranking (#1, #2, ...).
    ///  - "Posts" are videos: https://host/watch/{id}, 12 per site page.
    ///      latest videos  : /videos?page=N
    ///      channel videos : /@{slug}?type=videos&amp;sort=latest&amp;page=N
    ///      text search    : /search/results?search={text}&amp;page=N
    ///    Sent with "X-Requested-With: XMLHttpRequest" these return JSON: { "html": "...cards...", "hasMorePages": bool }.
    ///  - Each card carries the id, title, channel, duration (seconds) and publish time (unix seconds).
    ///  - The thumbnail is https://content.zavastream.com/{n}/{uuid}/thumbnail.jpg and the video is a plain
    ///    (unencrypted) HLS playlist next to it: .../index.m3u8. So no watch page has to be opened to find the video.
    ///  - There is no channel search on the site, so a name lookup tries the channel address directly.
    ///
    /// Requests go through the main relay (whatever is selected in the VPN menu), one at a time.
    /// If Cloudflare answers with its check page, a headless browser is tried once. If the check still
    /// asks for a human, the lookup stops with a "BornToBeFuck Error: ..." sentinel instead of retrying.
    /// </summary>
    public class BornToBeFuckAPI
    {
        public const string Domain = "borntobefuck.com";
        public const string ChannelService = "channel";

        private const string RootUrl = "https://borntobefuck.com";
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        private const string Proxy = Siphon.Services.Vpn.VpnService.MainProxy;

        // One Siphon page is 50 posts; the site serves 12 videos per page and 60 channels per page.
        private const int PageSize = 50;
        private const int SiteVideoPageSize = 12;

        // First artist crawl: 10 site pages (600 channels). The page model tops up 10 pages at a time after that.
        public const int InitialCrawlPages = 10;

        private const string ErrorPrefix = "BornToBeFuck Error: ";

        private static readonly Regex ThumbPattern = new(
            @"^https://content\.zavastream\.com/\d+/[0-9a-fA-F\-]+/thumbnail\.jpg$", RegexOptions.Compiled);
        private static readonly Regex SlugInText = new(@"@(?<slug>[A-Za-z0-9_\-\.]+)", RegexOptions.Compiled);
        private static readonly Regex PlainSlug = new(@"^[A-Za-z0-9_\-\.]+$", RegexOptions.Compiled);
        private static readonly Regex WatchId = new(@"/watch/(?<id>\d+)", RegexOptions.Compiled);
        private static readonly Regex VideoCount = new(@"(?<n>[\d,\.\s]+)\s*Videos", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HlsUrl = new(@"data-hls-url=""(?<u>[^""]+\.m3u8[^""]*)""", RegexOptions.Compiled);

        // ---- shared state (all instances) -------------------------------------------------

        private static readonly CookieContainer _cookies = new CookieContainer();
        private static readonly HttpClient _httpClient = CreateClient();

        // One request at a time, a short pause between them.
        private static readonly SemaphoreSlim _requestGate = new SemaphoreSlim(1, 1);
        private static DateTime _lastRequestUtc = DateTime.MinValue;
        private static readonly TimeSpan RequestSpacing = TimeSpan.FromMilliseconds(400);

        // The regional host borntobefuck.com sends us to (e.g. https://uk.borntobefuck.com).
        private static string _baseUrl;
        private static DateTime _baseResolvedUtc = DateTime.MinValue;

        // Channel header info (name, avatar, video count), so page 2, 3... don't refetch it.
        private static readonly ConcurrentDictionary<string, (ChannelInfo info, DateTime at)> _channelCache =
            new ConcurrentDictionary<string, (ChannelInfo, DateTime)>(StringComparer.OrdinalIgnoreCase);

        // Every video a lookup has seen, by id, so the downloader can skip the (Cloudflare protected) site.
        private static readonly ConcurrentDictionary<string, KnownVideo> _knownVideos =
            new ConcurrentDictionary<string, KnownVideo>();

        private readonly ILogger<BornToBeFuckAPI> _logger;

        // Browser fallback, only started when Cloudflare refuses the plain client.
        private IBrowser _browser;
        private IPage _browserPage;
        private bool _browserBlocked;

        /// <summary>
        /// Total page count for the lookup that just ran, or -1 when unknown.
        /// Read by ExternalIntegrationsModel to build the page selector.
        /// </summary>
        public int LastKnownPageCount { get; private set; } = -1;

        /// <summary>
        /// True when LastKnownPageCount came from the channel's own video count.
        /// </summary>
        public bool LastPageCountIsExact { get; private set; } = false;

        public BornToBeFuckAPI(ILogger<BornToBeFuckAPI> logger)
        {
            _logger = logger;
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

        public class CreatorResult
        {
            public string Id { get; set; }          // channel slug
            public string Name { get; set; }
            public string Service { get; set; }
            public string ProfileIconUrl { get; set; }
            public DateTime Updated { get; set; }
            public DateTime Indexed { get; set; }
            public int Favorited { get; set; }      // the site has no favourite counts
            public int Rank { get; set; }           // the site's own ranking (#1 = most watched)
            public string OriginalUrl { get; set; }
        }

        public class CreatorCrawlResult
        {
            public List<CreatorResult> Creators { get; set; } = new List<CreatorResult>();
            public string NextUrl { get; set; }
            public int PagesCrawled { get; set; }
        }

        public class KnownVideo
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public string Channel { get; set; }
            public string PlaylistUrl { get; set; }
            public string ThumbnailUrl { get; set; }
        }

        private class ChannelInfo
        {
            public string Slug { get; set; }
            public string Name { get; set; }
            public string AvatarUrl { get; set; }
            public int VideoCount { get; set; } = -1;
        }

        private class CloudflareBlockedException : Exception
        {
            public CloudflareBlockedException() : base("Cloudflare asked for a human check") { }
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PUBLIC: posts
        // ═════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// serviceType "channel": query is a channel (slug, @slug or channel URL).
        /// serviceType "all"    : empty query = latest videos, otherwise a text search
        ///                        (a channel URL or @slug still opens that channel).
        /// </summary>
        public async Task<List<PostResult>> FetchPostsAsync(string serviceType, string query, int offset)
        {
            LastKnownPageCount = -1;
            LastPageCountIsExact = false;

            try
            {
                query = (query ?? "").Trim();
                string slug = ParseChannelSlug(query, string.Equals(serviceType, ChannelService, StringComparison.OrdinalIgnoreCase));

                string listPath;
                ChannelInfo channel = null;

                if (!string.IsNullOrEmpty(slug))
                {
                    channel = await GetChannelInfoAsync(slug);
                    if (channel == null) return Sentinel("Not Found");

                    listPath = $"/@{Uri.EscapeDataString(channel.Slug)}?type=videos&sort=latest";
                }
                else if (!string.IsNullOrEmpty(query))
                {
                    listPath = $"/search/results?search={Uri.EscapeDataString(query)}";
                }
                else
                {
                    listPath = "/videos?";
                }

                // Siphon offset -> the site pages that hold posts [offset, offset + 49]
                int firstSitePage = offset / SiteVideoPageSize + 1;
                int lastSitePage = (offset + PageSize - 1) / SiteVideoPageSize + 1;
                int skip = offset - (firstSitePage - 1) * SiteVideoPageSize;

                var collected = new List<PostResult>();
                var seen = new HashSet<string>();
                bool moreOnSite = true;

                for (int sitePage = firstSitePage; sitePage <= lastSitePage && moreOnSite; sitePage++)
                {
                    string sep = listPath.EndsWith("?") ? "" : "&";
                    var (cards, hasMore) = await FetchVideoChunkAsync($"{listPath}{sep}page={sitePage}");

                    foreach (var card in cards)
                    {
                        if (seen.Add(card.Id)) collected.Add(card);
                    }

                    moreOnSite = hasMore && cards.Count > 0;
                }

                var page = collected.Skip(skip).Take(PageSize).ToList();

                int currentPage = offset / PageSize + 1;
                if (channel != null && channel.VideoCount >= 0)
                {
                    LastKnownPageCount = Math.Max(1, (int)Math.Ceiling(channel.VideoCount / (double)PageSize));
                    LastPageCountIsExact = true;
                }
                else
                {
                    bool morePages = moreOnSite || collected.Count > skip + PageSize;
                    LastKnownPageCount = morePages ? currentPage + 1 : currentPage;
                    LastPageCountIsExact = !morePages;
                }

                if (page.Count == 0) return Sentinel("End Of Posts");

                _logger.LogInformation("[BornToBeFuck] {Count} videos for '{Query}' (service {Service}, offset {Offset}).",
                    page.Count, string.IsNullOrEmpty(query) ? "latest" : query, serviceType, offset);

                return page;
            }
            catch (CloudflareBlockedException)
            {
                return Sentinel(ErrorPrefix + "Cloudflare is asking for a human check on the current connection. " +
                                "Switch Main to another VPN location (or rotate Tor) and try again.");
            }
            catch (Exception ex)
            {
                _logger.LogError("[BornToBeFuck] Fetch error: {Message}", ex.Message);
                return Sentinel(ErrorPrefix + "could not reach the site (" + ex.Message + ").");
            }
            finally
            {
                await CloseBrowserAsync();
            }
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PUBLIC: artists (channels)
        // ═════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Crawls the channel directory in ranking order. Pass the previous NextUrl to continue.
        /// </summary>
        public async Task<CreatorCrawlResult> CrawlCreatorsAsync(string resumeUrl = null, int maxPages = InitialCrawlPages)
        {
            var result = new CreatorCrawlResult();

            try
            {
                int startPage = 1;
                if (!string.IsNullOrWhiteSpace(resumeUrl))
                {
                    var m = Regex.Match(resumeUrl, @"[?&]page=(\d+)");
                    if (m.Success) startPage = Math.Max(1, int.Parse(m.Groups[1].Value));
                }

                int sitePage = startPage;
                bool hasMore = true;

                for (int i = 0; i < maxPages && hasMore; i++, sitePage++)
                {
                    var (body, status) = await GetAsync($"/channels?sort=mostWatched&page={sitePage}", xhr: true);
                    if (status != HttpStatusCode.OK || string.IsNullOrEmpty(body)) break;

                    var (html, more) = ReadChunk(body);
                    var creators = ParseChannelCards(html);

                    result.PagesCrawled++;
                    result.Creators.AddRange(creators);
                    hasMore = more && creators.Count > 0;
                }

                result.NextUrl = hasMore ? $"{RootUrl}/channels?sort=mostWatched&page={sitePage}" : null;

                _logger.LogInformation("[BornToBeFuck] Crawled {Pages} channel pages from page {Start}: {Count} channels (more: {More}).",
                    result.PagesCrawled, startPage, result.Creators.Count, hasMore);
            }
            catch (CloudflareBlockedException)
            {
                _logger.LogWarning("[BornToBeFuck] Cloudflare blocked the channel crawl.");
                result.NextUrl = resumeUrl;
            }
            catch (Exception ex)
            {
                _logger.LogError("[BornToBeFuck] Channel crawl error: {Message}", ex.Message);
                result.NextUrl = resumeUrl;
            }
            finally
            {
                await CloseBrowserAsync();
            }

            return result;
        }

        /// <summary>
        /// The site has no channel search, so try the name as a channel address
        /// ("Lily Phillips" -> @lily-phillips, @lily_phillips, @lilyphillips).
        /// </summary>
        public async Task<List<CreatorResult>> SearchCreatorsAsync(string query)
        {
            var found = new List<CreatorResult>();

            try
            {
                foreach (var slug in SlugCandidates(query))
                {
                    var info = await GetChannelInfoAsync(slug);
                    if (info == null) continue;

                    if (found.Any(f => string.Equals(f.Id, info.Slug, StringComparison.OrdinalIgnoreCase))) continue;

                    found.Add(new CreatorResult
                    {
                        Id = info.Slug,
                        Name = info.Name ?? info.Slug,
                        Service = ChannelService,
                        ProfileIconUrl = info.AvatarUrl,
                        Updated = DateTime.MinValue,
                        Indexed = DateTime.MinValue,
                        Favorited = 0,
                        Rank = int.MaxValue,
                        OriginalUrl = $"{RootUrl}/@{info.Slug}"
                    });
                }
            }
            catch (CloudflareBlockedException)
            {
                _logger.LogWarning("[BornToBeFuck] Cloudflare blocked the channel name lookup.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[BornToBeFuck] Channel name lookup failed: {Message}", ex.Message);
            }
            finally
            {
                await CloseBrowserAsync();
            }

            return found;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PUBLIC: helpers for the page model and the downloader
        // ═════════════════════════════════════════════════════════════════════════

        public static bool IsBornToBeFuckUrl(string url) =>
            !string.IsNullOrEmpty(url) &&
            (url.Contains("borntobefuck.com", StringComparison.OrdinalIgnoreCase) ||
             url.Contains("zavastream.com", StringComparison.OrdinalIgnoreCase));

        /// <summary>Headers for ffmpeg/ffprobe when reading the site's HLS playlists.</summary>
        public static string MediaHeaders =>
            $"User-Agent: {UserAgent}\r\nReferer: {RootUrl}/\r\nOrigin: {RootUrl}\r\n";

        public static string ParseWatchId(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            var m = WatchId.Match(url);
            return m.Success ? m.Groups["id"].Value : null;
        }

        /// <summary>A video a lookup has already listed (same app run), or null.</summary>
        public static KnownVideo GetKnownVideo(string watchId) =>
            watchId != null && _knownVideos.TryGetValue(watchId, out var v) ? v : null;

        /// <summary>
        /// Finds a video's HLS playlist and title from its watch id, using the site's player page
        /// (plain client first, then a headless browser if Cloudflare refuses).
        /// </summary>
        public async Task<KnownVideo> ResolveVideoAsync(string watchId)
        {
            var known = GetKnownVideo(watchId);
            if (known != null) return known;

            try
            {
                var (playerHtml, status) = await GetAsync($"/videos/{watchId}/player?lang=en", xhr: false);
                if (status != HttpStatusCode.OK || string.IsNullOrEmpty(playerHtml)) return null;

                var m = HlsUrl.Match(playerHtml);
                if (!m.Success) return null;

                var video = new KnownVideo
                {
                    Id = watchId,
                    PlaylistUrl = WebUtility.HtmlDecode(m.Groups["u"].Value),
                };

                // The watch page has the title and channel; the player page does not.
                var (watchHtml, watchStatus) = await GetAsync($"/watch/{watchId}", xhr: false);
                if (watchStatus == HttpStatusCode.OK && !string.IsNullOrEmpty(watchHtml))
                {
                    var doc = new HtmlDocument();
                    doc.LoadHtml(watchHtml);

                    string title = doc.DocumentNode.SelectSingleNode("//meta[@property='og:title']")?.GetAttributeValue("content", null)
                                   ?? doc.DocumentNode.SelectSingleNode("//title")?.InnerText;
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        title = WebUtility.HtmlDecode(title).Trim();
                        title = Regex.Replace(title, @"\s*-\s*BornToBeFuck\s*$", "", RegexOptions.IgnoreCase);
                        video.Title = title;
                    }
                }

                _knownVideos[watchId] = video;
                return video;
            }
            catch (CloudflareBlockedException)
            {
                _logger.LogWarning("[BornToBeFuck] Cloudflare blocked the player page for video {Id}.", watchId);
                return null;
            }
            finally
            {
                await CloseBrowserAsync();
            }
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: parsing
        // ═════════════════════════════════════════════════════════════════════════

        private async Task<(List<PostResult> cards, bool hasMore)> FetchVideoChunkAsync(string pathAndQuery)
        {
            var (body, status) = await GetAsync(pathAndQuery, xhr: true);

            if (status == HttpStatusCode.NotFound) return (new List<PostResult>(), false);
            if (status != HttpStatusCode.OK || string.IsNullOrEmpty(body))
                throw new Exception($"HTTP {(int)status} for {pathAndQuery}");

            var (html, hasMore) = ReadChunk(body);
            return (ParseVideoCards(html), hasMore);
        }

        /// <summary>
        /// The XHR endpoints answer { html, hasMorePages }. If a full page comes back instead
        /// (some proxies drop the header), parse the page and assume there may be more.
        /// </summary>
        private static (string html, bool hasMore) ReadChunk(string body)
        {
            string trimmed = body.TrimStart();
            if (trimmed.StartsWith("{"))
            {
                try
                {
                    using var json = JsonDocument.Parse(trimmed);
                    var root = json.RootElement;
                    string html = root.TryGetProperty("html", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : "";
                    bool more = root.TryGetProperty("hasMorePages", out var m) && m.ValueKind == JsonValueKind.True;
                    return (html ?? "", more);
                }
                catch (JsonException) { }
            }

            return (body, true);
        }

        private List<PostResult> ParseVideoCards(string html)
        {
            var results = new List<PostResult>();
            if (string.IsNullOrWhiteSpace(html)) return results;

            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var cards = doc.DocumentNode.SelectNodes("//div[@data-mid and contains(concat(' ', normalize-space(@class), ' '), ' video ')]");
            if (cards == null) return results;

            foreach (var card in cards)
            {
                string id = card.GetAttributeValue("data-mid", "");
                if (string.IsNullOrEmpty(id)) continue;

                string title = Clean(card.SelectSingleNode(".//*[contains(@class,'video-title')]")?.InnerText);
                string thumb = card.SelectSingleNode(".//img[contains(@class,'thumbnail')]")?.GetAttributeValue("src", null);
                thumb = thumb != null ? WebUtility.HtmlDecode(thumb) : null;

                string channelHref = card.SelectSingleNode(".//a[contains(@class,'profil')]")?.GetAttributeValue("href", null)
                                     ?? card.SelectSingleNode(".//a[.//p[contains(@class,'video-channel')]]")?.GetAttributeValue("href", null);
                string channelName = Clean(card.SelectSingleNode(".//p[contains(@class,'video-channel')]")?.InnerText);
                string channelSlug = channelHref != null ? SlugInText.Match(channelHref).Groups["slug"].Value : null;

                double duration = 0;
                var durNode = card.SelectSingleNode(".//*[@data-duration]");
                if (durNode != null)
                    double.TryParse(durNode.GetAttributeValue("data-duration", "0"), NumberStyles.Any, CultureInfo.InvariantCulture, out duration);

                DateTime published = DateTime.MinValue;
                var pubNode = card.SelectSingleNode(".//*[@data-published]");
                if (pubNode != null && long.TryParse(pubNode.GetAttributeValue("data-published", ""), out long unix) && unix > 0)
                    published = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;

                // The video's playlist sits next to its thumbnail.
                string playlist = thumb != null && ThumbPattern.IsMatch(thumb)
                    ? thumb.Substring(0, thumb.Length - "thumbnail.jpg".Length) + "index.m3u8"
                    : null;

                var post = new PostResult
                {
                    Id = id,
                    Title = string.IsNullOrEmpty(title) ? $"Video {id}" : title,
                    User = string.IsNullOrEmpty(channelName) ? channelSlug ?? "" : channelName,
                    Service = ChannelService,
                    ThumbnailUrl = thumb,
                    FirstVideoUrl = playlist,
                    OriginalUrl = $"{RootUrl}/watch/{id}",
                    AttachmentCount = 1,
                    HasVideo = true,
                    VideoDuration = duration,
                    Published = published
                };

                results.Add(post);

                if (playlist != null)
                {
                    _knownVideos[id] = new KnownVideo
                    {
                        Id = id,
                        Title = post.Title,
                        Channel = post.User,
                        PlaylistUrl = playlist,
                        ThumbnailUrl = thumb
                    };
                }
            }

            return results;
        }

        private static List<CreatorResult> ParseChannelCards(string html)
        {
            var results = new List<CreatorResult>();
            if (string.IsNullOrWhiteSpace(html)) return results;

            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var cards = doc.DocumentNode.SelectNodes("//li[contains(concat(' ', normalize-space(@class), ' '), ' card ')]");
            if (cards == null) return results;

            foreach (var card in cards)
            {
                string href = card.SelectSingleNode(".//a[contains(@class,'card-link')]")?.GetAttributeValue("href", null)
                              ?? card.SelectSingleNode(".//a[contains(@href,'/@')]")?.GetAttributeValue("href", null);
                if (href == null) continue;

                string slug = SlugInText.Match(href).Groups["slug"].Value;
                if (string.IsNullOrEmpty(slug)) continue;

                string name = Clean(card.SelectSingleNode(".//*[contains(@class,'card-title')]")?.InnerText);
                string avatar = card.SelectSingleNode(".//img[contains(@class,'bbav__img')]")?.GetAttributeValue("src", null)
                                ?? card.SelectSingleNode(".//img[contains(@class,'model-image')]")?.GetAttributeValue("src", null);

                int rank = int.MaxValue;
                var rankText = Clean(card.SelectSingleNode(".//*[contains(@class,'bbav__rank')]")?.InnerText);
                if (!string.IsNullOrEmpty(rankText) && int.TryParse(rankText.TrimStart('#'), out int r)) rank = r;

                DateTime created = DateTime.MinValue;
                var infos = card.SelectSingleNode(".//*[@data-created]");
                if (infos != null && long.TryParse(infos.GetAttributeValue("data-created", ""), out long unix) && unix > 0)
                    created = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;

                results.Add(new CreatorResult
                {
                    Id = slug,
                    Name = string.IsNullOrEmpty(name) ? slug : name,
                    Service = ChannelService,
                    ProfileIconUrl = avatar != null ? WebUtility.HtmlDecode(avatar) : null,
                    Updated = created,
                    Indexed = created,
                    Favorited = 0,
                    Rank = rank,
                    OriginalUrl = $"{RootUrl}/@{slug}"
                });
            }

            return results;
        }

        private async Task<ChannelInfo> GetChannelInfoAsync(string slug)
        {
            if (_channelCache.TryGetValue(slug, out var cached) && cached.at > DateTime.UtcNow.AddHours(-1))
                return cached.info;

            var (html, status) = await GetAsync($"/@{Uri.EscapeDataString(slug)}", xhr: false);

            if (status == HttpStatusCode.NotFound) return null;
            if (status != HttpStatusCode.OK || string.IsNullOrEmpty(html))
                throw new Exception($"HTTP {(int)status} for channel {slug}");

            var info = ParseChannelPage(slug, html);
            if (info == null) return null;

            _channelCache[slug] = (info, DateTime.UtcNow);
            return info;
        }

        private static ChannelInfo ParseChannelPage(string slug, string html)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            // A missing channel can also come back as a normal page without a channel header.
            var nameNode = doc.DocumentNode.SelectSingleNode("//h1[contains(@class,'channel-name')]");
            if (nameNode == null) return null;

            // The header also shows the previous and next ranked channels' avatars (inside links),
            // so take the avatar that sits directly in the header, or the message button's copy of it.
            string avatar = doc.DocumentNode
                .SelectSingleNode("//div[contains(concat(' ', normalize-space(@class), ' '), ' channel-profil ')]/div[contains(@class,'bbav')]//img[contains(@class,'bbav__img')]")
                ?.GetAttributeValue("src", null)
                ?? doc.DocumentNode.SelectSingleNode("//*[@data-user-avatar]")?.GetAttributeValue("data-user-avatar", null);

            var info = new ChannelInfo
            {
                Slug = slug,
                Name = Clean(nameNode.InnerText),
                AvatarUrl = avatar != null ? WebUtility.HtmlDecode(avatar) : null
            };

            var stats = doc.DocumentNode.SelectSingleNode("//*[contains(@class,'channel-stats')]");
            if (stats != null)
            {
                var m = VideoCount.Match(Clean(stats.InnerText) ?? "");
                if (m.Success)
                {
                    string digits = Regex.Replace(m.Groups["n"].Value, @"[^\d]", "");
                    if (int.TryParse(digits, out int count)) info.VideoCount = count;
                }
            }

            return info;
        }

        /// <summary>
        /// "@slug", "https://xx.borntobefuck.com/@slug", or (when the Channel service is picked) a bare slug.
        /// </summary>
        public static string ParseChannelSlug(string input, bool bareSlugAllowed)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            input = input.Trim();

            var m = SlugInText.Match(input);
            if (m.Success && (input.StartsWith("@") || input.Contains("borntobefuck", StringComparison.OrdinalIgnoreCase) || input.StartsWith("/@")))
                return m.Groups["slug"].Value;

            if (bareSlugAllowed)
            {
                if (PlainSlug.IsMatch(input)) return input;

                // A display name ("Lily Phillips") -> the site's usual slug form
                return SlugCandidates(input).FirstOrDefault();
            }

            return null;
        }

        private static IEnumerable<string> SlugCandidates(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) yield break;

            string fromUrl = ParseChannelSlug(query, false);
            if (!string.IsNullOrEmpty(fromUrl))
            {
                yield return fromUrl;
                yield break;
            }

            string lower = query.Trim().ToLowerInvariant();
            string words = Regex.Replace(lower, @"[^a-z0-9]+", " ").Trim();
            if (words.Length == 0) yield break;

            var seen = new HashSet<string>();
            foreach (var candidate in new[] { words.Replace(' ', '-'), words.Replace(' ', '_'), words.Replace(" ", "") })
            {
                if (seen.Add(candidate)) yield return candidate;
            }
        }

        private static string Clean(string text) =>
            string.IsNullOrEmpty(text) ? text : Regex.Replace(WebUtility.HtmlDecode(text), @"\s+", " ").Trim();

        private static List<PostResult> Sentinel(string id) =>
            new List<PostResult> { new PostResult { Id = id } };

        // ═════════════════════════════════════════════════════════════════════════
        //  PRIVATE: HTTP (plain client first, headless browser if Cloudflare refuses)
        // ═════════════════════════════════════════════════════════════════════════

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                Proxy = new WebProxy(Proxy),
                UseProxy = true,
                CookieContainer = _cookies,
                UseCookies = true,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All
            };

            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-GB,en;q=0.9");
            return client;
        }

        private async Task<string> GetBaseUrlAsync()
        {
            if (_baseUrl != null && _baseResolvedUtc > DateTime.UtcNow.AddHours(-6)) return _baseUrl;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, RootUrl + "/");
                req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
                using var resp = await SendThrottledAsync(req);

                var final = resp.RequestMessage?.RequestUri;
                if (final != null && final.Host.EndsWith(Domain, StringComparison.OrdinalIgnoreCase))
                {
                    _baseUrl = $"{final.Scheme}://{final.Host}";
                    _baseResolvedUtc = DateTime.UtcNow;
                    _logger.LogInformation("[BornToBeFuck] Using {Base}.", _baseUrl);
                    return _baseUrl;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[BornToBeFuck] Could not resolve the regional host: {Message}", ex.Message);
            }

            return RootUrl;
        }

        private async Task<(string body, HttpStatusCode status)> GetAsync(string pathAndQuery, bool xhr)
        {
            string baseUrl = await GetBaseUrlAsync();
            string url = baseUrl + pathAndQuery;

            if (!_browserBlocked && _browserPage == null)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    if (xhr)
                    {
                        req.Headers.Add("X-Requested-With", "XMLHttpRequest");
                        req.Headers.Accept.ParseAdd("application/json, text/plain, */*");
                    }
                    else
                    {
                        req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
                    }

                    using var resp = await SendThrottledAsync(req);
                    string body = await resp.Content.ReadAsStringAsync();

                    if (!IsChallenge(resp, body))
                    {
                        _logger.LogDebug("[BornToBeFuck] {Status} {Url} len={Len}", (int)resp.StatusCode, url, body.Length);
                        return (body, resp.StatusCode);
                    }

                    _logger.LogWarning("[BornToBeFuck] Cloudflare check on {Url}; trying the browser.", url);
                }
                catch (HttpRequestException ex)
                {
                    _logger.LogWarning("[BornToBeFuck] Request failed for {Url}: {Message}", url, ex.Message);
                    throw;
                }
            }

            return await BrowserGetAsync(url, xhr);
        }

        private static async Task<HttpResponseMessage> SendThrottledAsync(HttpRequestMessage req)
        {
            await _requestGate.WaitAsync();
            try
            {
                var wait = _lastRequestUtc + RequestSpacing - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);

                return await _httpClient.SendAsync(req);
            }
            finally
            {
                _lastRequestUtc = DateTime.UtcNow;
                _requestGate.Release();
            }
        }

        private static bool IsChallenge(HttpResponseMessage resp, string body)
        {
            if (resp.Headers.TryGetValues("cf-mitigated", out var mitigated) &&
                mitigated.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (resp.StatusCode != HttpStatusCode.Forbidden && resp.StatusCode != HttpStatusCode.ServiceUnavailable)
                return false;

            return IsChallengeHtml(body);
        }

        private static bool IsChallengeHtml(string body) =>
            !string.IsNullOrEmpty(body) &&
            (body.Contains("<title>Just a moment", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase));

        private const string BrowserFetchScript = @"async (u, xhr) => {
            const headers = xhr ? { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json, text/plain, */*' } : {};
            const r = await fetch(u, { credentials: 'include', headers });
            return { status: r.status, body: await r.text() };
        }";

        private async Task<(string body, HttpStatusCode status)> BrowserGetAsync(string url, bool xhr)
        {
            if (_browserBlocked) throw new CloudflareBlockedException();

            var page = await EnsureBrowserPageAsync(url);

            await _requestGate.WaitAsync();
            try
            {
                var wait = _lastRequestUtc + RequestSpacing - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);

                var result = await page.EvaluateFunctionAsync<JsonElement>(BrowserFetchScript, url, xhr);
                int status = result.GetProperty("status").GetInt32();
                string body = result.GetProperty("body").GetString() ?? "";

                if ((status == 403 || status == 503) && IsChallengeHtml(body))
                {
                    _browserBlocked = true;
                    throw new CloudflareBlockedException();
                }

                return (body, (HttpStatusCode)status);
            }
            finally
            {
                _lastRequestUtc = DateTime.UtcNow;
                _requestGate.Release();
            }
        }

        private async Task<IPage> EnsureBrowserPageAsync(string firstUrl)
        {
            if (_browserPage != null) return _browserPage;

            await new BrowserFetcher().DownloadAsync();
            _browser = await Puppeteer.LaunchAsync(new LaunchOptions
            {
                Headless = true,
                Args = new[] { "--no-sandbox", "--disable-setuid-sandbox", $"--proxy-server={Proxy}" }
            });

            var page = await _browser.NewPageAsync();
            await page.SetUserAgentAsync(UserAgent);

            var origin = new Uri(firstUrl).GetLeftPart(UriPartial.Authority);
            try
            {
                await page.GoToAsync(origin + "/", new NavigationOptions
                {
                    WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded },
                    Timeout = 45_000
                });
            }
            catch (NavigationException) { /* check what loaded below */ }

            // Cloudflare's automatic check clears by itself within a few seconds. One that wants a
            // click never clears here, and we stop rather than keep retrying.
            for (int i = 0; i < 10; i++)
            {
                string title = await page.GetTitleAsync();
                if (!title.StartsWith("Just a moment", StringComparison.OrdinalIgnoreCase)) break;
                await Task.Delay(2000);
            }

            if ((await page.GetTitleAsync()).StartsWith("Just a moment", StringComparison.OrdinalIgnoreCase))
            {
                _browserBlocked = true;
                await CloseBrowserAsync();
                throw new CloudflareBlockedException();
            }

            // Remember the regional host the browser landed on.
            var landed = new Uri(page.Url);
            if (landed.Host.EndsWith(Domain, StringComparison.OrdinalIgnoreCase))
            {
                _baseUrl = $"{landed.Scheme}://{landed.Host}";
                _baseResolvedUtc = DateTime.UtcNow;
            }

            _browserPage = page;
            return page;
        }

        private async Task CloseBrowserAsync()
        {
            _browserPage = null;
            if (_browser == null) return;

            try { await _browser.CloseAsync(); } catch { }
            _browser = null;
        }
    }
}
