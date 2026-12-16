// Services/LookupServices/BunkrAPI.cs
using HtmlAgilityPack;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Services.LookupServices
{
    /// <summary>
    /// Bunkr lookup. In Siphon terms the albums listed on balbums.st are the "artists",
    /// and the files inside a bunkr.cr album are that artist's "posts".
    ///
    /// Neither site has a JSON API, so everything is read from the HTML:
    ///   balbums.st/?search=&amp;mode=broad&amp;per=100&amp;sort=latest&amp;page=N  – album cards + "PAGE x / y"
    ///   bunkr.cr/a/{album}?advanced=1                                     – every file in the album, as window.albumFiles
    ///   bunkr.cr/f/{file}                                                 – the file's CDN address (jsCDN) and signing endpoint
    ///   glb-apisign.cdn.cr/sign?path=/storage/media/{name}                – {token, ex}, valid for about 2 hours
    /// Downloads are queued with the /f/ page URL, which BunkrDownloader already handles.
    /// </summary>
    public class BunkrAPI
    {
        private const string AlbumsDomain = "balbums.st";
        private const string FilesDomain = "bunkr.cr";
        public const string ServiceName = "bunkr";

        // The caller advances Offset in steps of 50, so one "page" == 50 files.
        private const int PageSize = 50;

        // balbums lets us ask for 20, 40, 60 or 100 albums per page.
        private const int AlbumsPerListingPage = 100;

        // Listing pages walked by the first crawl. The page model tops this up when the
        // user browses past the end (ExtendBatchPages at a time).
        private const int DefaultCrawlPages = 5;

        // Listing pages walked by a live name search.
        private const int DefaultSearchPages = 3;

        // A signed CDN link is refused once it expires, so stop using it a bit early.
        private static readonly TimeSpan SignedUrlSafetyMargin = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan AlbumCacheLifetime = TimeSpan.FromMinutes(5);

        private static readonly HttpClient _httpClient = BuildHttpClient();

        // Be gentle with both sites: 3 page requests at once, with a short gap between them.
        private static readonly SemaphoreSlim _requestGate = new(3, 3);
        private static readonly TimeSpan RequestGap = TimeSpan.FromMilliseconds(250);

        private static readonly ConcurrentDictionary<string, (Album album, DateTime cachedAt)> _albumCache =
            new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, (string url, DateTimeOffset expires)> _signedUrlCache =
            new(StringComparer.Ordinal);

        private readonly ILogger<BunkrAPI> _logger;

        /// <summary>Total page count for the album that was just read, or -1 when unknown.</summary>
        public int LastKnownPageCount { get; private set; } = -1;

        /// <summary>Always true once an album was read: the album page lists every file.</summary>
        public bool LastPageCountIsExact { get; private set; } = false;

        public BunkrAPI(ILogger<BunkrAPI> logger)
        {
            _logger = logger;
        }

        // ─── Result Models ────────────────────────────────────────────────────────

        public class PostResult
        {
            public string Id { get; set; } = "";
            public string Title { get; set; } = "";
            public string User { get; set; } = "";
            public string Service { get; set; } = ServiceName;
            public string? ThumbnailUrl { get; set; }
            public string? FirstVideoUrl { get; set; }
            public string OriginalUrl { get; set; } = "";
            public int AttachmentCount { get; set; } = 1;
            public bool HasVideo { get; set; }
            public DateTime Published { get; set; }
        }

        public class CreatorResult
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string Service { get; set; } = ServiceName;
            public string ProfileIconUrl { get; set; } = "";
            public DateTime Updated { get; set; } = DateTime.MinValue;
            public DateTime Indexed { get; set; } = DateTime.MinValue;

            /// <summary>Number of files in the album (balbums shows no favourites).</summary>
            public int Favorited { get; set; }
        }

        public class CreatorCrawlResult
        {
            public List<CreatorResult> Creators { get; set; } = new();
            public string? NextUrl { get; set; }
            public int PagesCrawled { get; set; }
        }

        public class AlbumFile
        {
            public long Id { get; set; }
            public string Name { get; set; } = "";
            public string Original { get; set; } = "";
            public string Slug { get; set; } = "";
            public string Type { get; set; } = "";
            public string Extension { get; set; } = "";
            public long Size { get; set; }
            public string Timestamp { get; set; } = "";
            public string Thumbnail { get; set; } = "";
            public string CdnEndpoint { get; set; } = "";

            public bool IsVideo =>
                Extension.Equals("Video", StringComparison.OrdinalIgnoreCase) ||
                Type.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
        }

        public class Album
        {
            public string Slug { get; set; } = "";
            public string Title { get; set; } = "";
            public List<AlbumFile> Files { get; set; } = new();
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  ARTISTS: albums listed on balbums.st
        // ═════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Walks the balbums listing (newest first) for at most maxPages pages and hands
        /// back where it stopped, so the caller can continue later.
        /// </summary>
        public async Task<CreatorCrawlResult> CrawlCreatorsAsync(string? startUrl = null, int maxPages = DefaultCrawlPages)
        {
            string? currentUrl = string.IsNullOrWhiteSpace(startUrl) ? BuildListingUrl("", 1) : startUrl;
            var result = new CreatorCrawlResult();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            _logger.LogInformation("[Bunkr] Crawling albums from {Url} (max {Max} pages)", currentUrl, maxPages);

            while (currentUrl != null && result.PagesCrawled < maxPages)
            {
                var (html, status) = await GetHtmlAsync(currentUrl);
                if (html == null || status != HttpStatusCode.OK)
                {
                    _logger.LogWarning("[Bunkr] Album listing returned {Status} for {Url}", (int)status, currentUrl);
                    break;
                }

                var page = ParseAlbumListing(html);
                result.PagesCrawled++;

                int added = 0;
                foreach (var album in page.Albums)
                {
                    if (seen.Add(album.Id)) { result.Creators.Add(album); added++; }
                }

                if (page.Albums.Count == 0)
                {
                    currentUrl = null;
                    break;
                }

                currentUrl = NextListingUrl(currentUrl, page.CurrentPage, page.TotalPages);
            }

            result.NextUrl = currentUrl;

            _logger.LogInformation("[Bunkr] Album crawl finished: {Count} albums over {Pages} pages. More: {More}",
                result.Creators.Count, result.PagesCrawled, result.NextUrl != null);

            return result;
        }

        public async Task<List<CreatorResult>> FetchCreatorsAsync()
        {
            var crawl = await CrawlCreatorsAsync(null, DefaultCrawlPages);
            return crawl.Creators;
        }

        /// <summary>
        /// Uses balbums' own title search, since the local cache only holds the albums
        /// crawled so far. A pasted album URL or ID is returned as-is.
        /// </summary>
        public async Task<List<CreatorResult>> SearchCreatorsAsync(string query, int maxPages = DefaultSearchPages)
        {
            var results = new List<CreatorResult>();
            if (string.IsNullOrWhiteSpace(query)) return results;

            string q = query.Trim();

            // A pasted album link: read the album itself for its title and cover.
            string? slug = ParseAlbumSlug(q, allowBareId: false);
            if (slug != null)
            {
                var album = await GetAlbumAsync(slug);
                if (album.album != null)
                {
                    results.Add(new CreatorResult
                    {
                        Id = slug,
                        Name = album.album.Title,
                        ProfileIconUrl = TagThumbnail(album.album.Files.FirstOrDefault()?.Thumbnail, $"a:{slug}") ?? "",
                        Favorited = album.album.Files.Count
                    });
                }
                return results;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? url = BuildListingUrl(q, 1);

            for (int i = 0; i < maxPages && url != null; i++)
            {
                var (html, status) = await GetHtmlAsync(url);
                if (html == null || status != HttpStatusCode.OK) break;

                var page = ParseAlbumListing(html);
                foreach (var album in page.Albums)
                    if (seen.Add(album.Id)) results.Add(album);

                if (page.Albums.Count == 0) break;
                url = NextListingUrl(url, page.CurrentPage, page.TotalPages);
            }

            _logger.LogInformation("[Bunkr] balbums search '{Query}' returned {Count} albums", q, results.Count);
            return results;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  POSTS: the files of one bunkr.cr album
        // ═════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Returns one page (50 files) of an album. albumInput is an album ID, a
        /// bunkr album URL or a balbums card link. Videos on the page get a signed CDN
        /// link so durations and previews work; the queued URL is always the /f/ page.
        /// </summary>
        public async Task<List<PostResult>> FetchPostsAsync(string albumInput, int offset, bool resolveVideoUrls = true)
        {
            LastKnownPageCount = -1;
            LastPageCountIsExact = false;

            string? slug = ParseAlbumSlug(albumInput, allowBareId: true);
            if (slug == null)
            {
                _logger.LogWarning("[Bunkr] '{Input}' is not a Bunkr album ID or URL", albumInput);
                return new List<PostResult> { new() { Id = "Not Found" } };
            }

            var (album, status) = await GetAlbumAsync(slug);

            if (album == null)
            {
                if (status == HttpStatusCode.NotFound)
                    return new List<PostResult> { new() { Id = "Not Found" } };

                return new List<PostResult>
                {
                    new() { Id = $"Bunkr Error: could not load album {slug} (HTTP {(int)status}). Try again later." }
                };
            }

            int total = album.Files.Count;
            LastKnownPageCount = total == 0 ? 0 : (int)Math.Ceiling(total / (double)PageSize);
            LastPageCountIsExact = true;

            if (offset < 0) offset = 0;
            if (offset >= total)
                return new List<PostResult> { new() { Id = "End Of Posts" } };

            var pageFiles = album.Files.Skip(offset).Take(PageSize).ToList();

            var posts = pageFiles.Select(f => new PostResult
            {
                Id = f.Slug,
                Title = string.IsNullOrWhiteSpace(f.Original) ? f.Name : f.Original,
                User = album.Title,
                Service = ServiceName,
                ThumbnailUrl = TagThumbnail(f.Thumbnail, $"f:{f.Slug}:{(f.IsVideo ? "v" : "i")}"),
                OriginalUrl = $"https://{FilesDomain}/f/{f.Slug}",
                AttachmentCount = 1,
                HasVideo = f.IsVideo,
                Published = ParseTimestamp(f.Timestamp)
            }).ToList();

            if (resolveVideoUrls)
            {
                var videos = posts.Where(p => p.HasVideo).ToList();
                if (videos.Count > 0)
                {
                    _logger.LogInformation("[Bunkr] Resolving {Count} video links for album {Slug}", videos.Count, slug);
                    await Task.WhenAll(videos.Select(async p => p.FirstVideoUrl = await GetSignedMediaUrlAsync(p.Id)));
                }
            }

            return posts;
        }

        private async Task<(Album? album, HttpStatusCode status)> GetAlbumAsync(string slug)
        {
            if (_albumCache.TryGetValue(slug, out var cached) && DateTime.UtcNow - cached.cachedAt < AlbumCacheLifetime)
                return (cached.album, HttpStatusCode.OK);

            var (html, status) = await GetHtmlAsync($"https://{FilesDomain}/a/{slug}?advanced=1");
            if (html == null || status != HttpStatusCode.OK) return (null, status);

            var files = ParseAlbumFiles(html);
            string title = ParseAlbumTitle(html) ?? slug;

            if (files.Count == 0 && !html.Contains("window.albumFiles", StringComparison.Ordinal))
            {
                _logger.LogWarning("[Bunkr] Album page for {Slug} had no file list (layout change or block page?)", slug);
                return (null, HttpStatusCode.UnprocessableEntity);
            }

            var album = new Album { Slug = slug, Title = title, Files = files };
            _albumCache[slug] = (album, DateTime.UtcNow);

            _logger.LogInformation("[Bunkr] Album {Slug} '{Title}': {Count} files ({Videos} videos)",
                slug, title, files.Count, files.Count(f => f.IsVideo));

            return (album, HttpStatusCode.OK);
        }

        /// <summary>
        /// Reads the file page for its CDN address (videos and images both have one), then
        /// asks Bunkr's signing endpoint for a token. Returns null when either step fails
        /// (the post still shows and queues).
        /// </summary>
        private async Task<string?> GetSignedMediaUrlAsync(string fileSlug)
        {
            if (_signedUrlCache.TryGetValue(fileSlug, out var cached) &&
                cached.expires - SignedUrlSafetyMargin > DateTimeOffset.UtcNow)
                return cached.url;

            try
            {
                var (html, status) = await GetHtmlAsync($"https://{FilesDomain}/f/{fileSlug}");
                if (html == null || status != HttpStatusCode.OK) return null;

                var (cdnUrl, signUrl) = ParseFilePage(html);
                if (cdnUrl == null || !Uri.TryCreate(cdnUrl, UriKind.Absolute, out var cdnUri)) return null;

                if (signUrl == null || !Uri.TryCreate(signUrl, UriKind.Absolute, out var signUri))
                    return cdnUrl; // nothing to sign with – try the plain address

                string path = Uri.UnescapeDataString(cdnUri.AbsolutePath);
                string signRequest = $"{signUri.GetLeftPart(UriPartial.Path)}?path={Uri.EscapeDataString(path)}";

                string? json = await GetStringAsync(signRequest, "application/json");
                if (json == null) return null;

                var node = JsonNode.Parse(json);
                string? token = node?["token"]?.ToString();
                string? ex = node?["ex"]?.ToString();
                if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(ex)) return null;

                var builder = new UriBuilder(cdnUri) { Query = $"token={Uri.EscapeDataString(token)}&ex={Uri.EscapeDataString(ex)}" };
                string signed = builder.Uri.AbsoluteUri;

                var expires = long.TryParse(ex, out long exSeconds)
                    ? DateTimeOffset.FromUnixTimeSeconds(exSeconds)
                    : DateTimeOffset.UtcNow.AddHours(1);

                _signedUrlCache[fileSlug] = (signed, expires);
                return signed;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Bunkr] Could not resolve video link for {Slug}: {Msg}", fileSlug, ex.Message);
                return null;
            }
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  THUMBNAILS
        //  Bunkr's thumbnail host (static.scdn.st) often answers 404/502/504, even on
        //  bunkr.cr itself. Each thumbnail URL we hand out carries a "#siphon-bunkr="
        //  fragment naming the file (f:{slug}:v|i) or album (a:{slug}) it belongs to.
        //  Fragments are never sent to the server, but the image proxy can read them to
        //  fall back to the real file on Bunkr's CDN when the thumbnail fails.
        // ═════════════════════════════════════════════════════════════════════════

        private const string ThumbTag = "#siphon-bunkr=";
        private const string ThumbnailHost = "static.scdn.st";
        private const long MaxFallbackImageBytes = 25L * 1024 * 1024;

        private static readonly HttpClient _thumbClient = BuildThumbClient();

        private static string? TagThumbnail(string? thumbnail, string tag)
        {
            if (string.IsNullOrWhiteSpace(thumbnail)) return null;
            int hash = thumbnail.IndexOf('#');
            string bare = hash >= 0 ? thumbnail[..hash] : thumbnail;
            return bare + ThumbTag + tag;
        }

        private static string StripFragment(string url)
        {
            int hash = url.IndexOf('#');
            return hash >= 0 ? url[..hash] : url;
        }

        /// <summary>True for a Bunkr thumbnail, tagged by this class or straight from static.scdn.st.</summary>
        public static bool IsBunkrThumbnail(string? url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            if (url.Contains(ThumbTag, StringComparison.Ordinal)) return true;
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                   uri.Host.Equals(ThumbnailHost, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Key that stays the same while the file's signed CDN link changes (for disk caches).</summary>
        public static string ThumbnailCacheKey(string url) => "bunkr-thumb:" + url;

        /// <summary>Tries the thumbnail host once, with a short timeout. Null when it fails.</summary>
        public async Task<(byte[] Data, string ContentType)?> FetchThumbnailAsync(string url, CancellationToken token)
        {
            string bare = StripFragment(url);
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(8));

                using var req = new HttpRequestMessage(HttpMethod.Get, bare);
                req.Headers.Referrer = new Uri($"https://{FilesDomain}/");
                using var resp = await _thumbClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                string contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (!resp.IsSuccessStatusCode || !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogDebug("[Bunkr] Thumbnail host gave {Status} for {Url}", (int)resp.StatusCode, bare);
                    return null;
                }

                var data = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                return data.Length > 0 ? (data, contentType) : null;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger.LogDebug("[Bunkr] Thumbnail host failed for {Url}: {Msg}", bare, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Works out which real file a (failed) thumbnail stands for and returns a signed
        /// CDN link to it. For an album cover that is the album file with the same
        /// thumbnail, otherwise the album's first image, otherwise its first file.
        /// </summary>
        public async Task<(string? MediaUrl, bool IsVideo)> ResolveThumbnailFallbackAsync(string url)
        {
            int at = url.IndexOf(ThumbTag, StringComparison.Ordinal);
            if (at < 0) return (null, false);

            string[] parts = url[(at + ThumbTag.Length)..].Split(':');
            if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1])) return (null, false);

            if (parts[0] == "f")
            {
                bool isVideo = parts.Length > 2 && parts[2] == "v";
                return (await GetSignedMediaUrlAsync(parts[1]), isVideo);
            }

            if (parts[0] == "a")
            {
                var (album, _) = await GetAlbumAsync(parts[1]);
                if (album == null || album.Files.Count == 0) return (null, false);

                string bare = StripFragment(url);
                var file = album.Files.FirstOrDefault(f => string.Equals(f.Thumbnail, bare, StringComparison.OrdinalIgnoreCase))
                           ?? album.Files.FirstOrDefault(f => f.Extension.Equals("Image", StringComparison.OrdinalIgnoreCase))
                           ?? album.Files[0];

                return (await GetSignedMediaUrlAsync(file.Slug), file.IsVideo);
            }

            return (null, false);
        }

        /// <summary>Downloads a full-size image from Bunkr's CDN (used as a stand-in thumbnail).</summary>
        public async Task<(byte[] Data, string ContentType)?> FetchCdnImageAsync(string signedUrl, CancellationToken token)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(30));

                using var req = new HttpRequestMessage(HttpMethod.Get, signedUrl);
                req.Headers.Referrer = new Uri($"https://{FilesDomain}/");
                using var resp = await _thumbClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                string contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
                long? length = resp.Content.Headers.ContentLength;

                if (!resp.IsSuccessStatusCode || !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                    (length.HasValue && length.Value > MaxFallbackImageBytes))
                {
                    _logger.LogWarning("[Bunkr] CDN image fallback refused ({Status}, {Type}, {Len} bytes)",
                        (int)resp.StatusCode, contentType, length);
                    return null;
                }

                var data = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                return data.Length > 0 ? (data, contentType) : null;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning("[Bunkr] CDN image fallback failed: {Msg}", ex.Message);
                return null;
            }
        }

        private static HttpClient BuildThumbClient()
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true
            };

            var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Accept.ParseAdd("image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
            return client;
        }

        // ═════════════════════════════════════════════════════════════════════════
        //  Parsing (public static so they can be checked against saved pages)
        // ═════════════════════════════════════════════════════════════════════════

        public class AlbumListingPage
        {
            public List<CreatorResult> Albums { get; set; } = new();
            public int CurrentPage { get; set; } = 1;
            public int TotalPages { get; set; } = 1;
        }

        public static AlbumListingPage ParseAlbumListing(string html)
        {
            var page = new AlbumListingPage();
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var cards = doc.DocumentNode.SelectNodes("//a[contains(@href, '/a/')]");
            if (cards != null)
            {
                foreach (var card in cards)
                {
                    string href = WebUtility.HtmlDecode(card.GetAttributeValue("href", ""));
                    string? slug = ParseAlbumSlug(href, allowBareId: false);
                    if (slug == null) continue;

                    string title = WebUtility.HtmlDecode(card.SelectSingleNode(".//h3")?.InnerText ?? "").Trim();
                    var img = card.SelectSingleNode(".//img");
                    if (string.IsNullOrEmpty(title))
                        title = WebUtility.HtmlDecode(img?.GetAttributeValue("alt", "") ?? "").Trim();
                    if (string.IsNullOrEmpty(title)) title = slug;

                    var filesMatch = Regex.Match(card.InnerText, @"([\d,]+)\s*files?", RegexOptions.IgnoreCase);
                    int files = filesMatch.Success && int.TryParse(filesMatch.Groups[1].Value.Replace(",", ""), out int n) ? n : 0;

                    page.Albums.Add(new CreatorResult
                    {
                        Id = slug,
                        Name = title,
                        Service = ServiceName,
                        ProfileIconUrl = TagThumbnail(WebUtility.HtmlDecode(img?.GetAttributeValue("src", "") ?? ""), $"a:{slug}") ?? "",
                        Favorited = files
                    });
                }
            }

            var pageMatch = Regex.Match(html, @"PAGE\s+(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase);
            if (pageMatch.Success)
            {
                page.CurrentPage = int.Parse(pageMatch.Groups[1].Value);
                page.TotalPages = int.Parse(pageMatch.Groups[2].Value);
            }

            return page;
        }

        // Matches  key: "string"  or  key: 123  inside the window.albumFiles literal.
        private static readonly Regex AlbumFieldRegex = new(
            @"(?<key>[A-Za-z_]\w*)\s*:\s*(?:""(?<s>(?:[^""\\]|\\.)*)""|(?<n>-?\d+))",
            RegexOptions.Compiled);

        public static List<AlbumFile> ParseAlbumFiles(string html)
        {
            var files = new List<AlbumFile>();

            int start = html.IndexOf("window.albumFiles", StringComparison.Ordinal);
            if (start < 0) return files;

            int arrayStart = html.IndexOf('[', start);
            if (arrayStart < 0) return files;

            int end = html.IndexOf("</script>", arrayStart, StringComparison.OrdinalIgnoreCase);
            string block = end > arrayStart ? html.Substring(arrayStart, end - arrayStart) : html.Substring(arrayStart);

            AlbumFile? current = null;
            foreach (Match m in AlbumFieldRegex.Matches(block))
            {
                string key = m.Groups["key"].Value;
                string value = m.Groups["s"].Success ? UnescapeJs(m.Groups["s"].Value) : m.Groups["n"].Value;

                if (key == "id")
                {
                    if (current != null && !string.IsNullOrEmpty(current.Slug)) files.Add(current);
                    current = new AlbumFile { Id = long.TryParse(value, out long id) ? id : 0 };
                    continue;
                }

                if (current == null) continue;

                switch (key)
                {
                    case "name": current.Name = value; break;
                    case "original": current.Original = value; break;
                    case "slug": current.Slug = value; break;
                    case "type": current.Type = value; break;
                    case "extension": current.Extension = value; break;
                    case "size": current.Size = long.TryParse(value, out long size) ? size : 0; break;
                    case "timestamp": current.Timestamp = value; break;
                    case "thumbnail": current.Thumbnail = value; break;
                    case "cdnEndpoint": current.CdnEndpoint = value; break;
                }
            }

            if (current != null && !string.IsNullOrEmpty(current.Slug)) files.Add(current);
            return files;
        }

        public static string? ParseAlbumTitle(string html)
        {
            var og = Regex.Match(html, @"<meta\s+property=""og:title""\s+content=""([^""]*)""", RegexOptions.IgnoreCase);
            if (og.Success && !string.IsNullOrWhiteSpace(og.Groups[1].Value))
                return WebUtility.HtmlDecode(og.Groups[1].Value).Trim();

            var h1 = Regex.Match(html, @"<h1[^>]*>([^<]+)</h1>", RegexOptions.IgnoreCase);
            if (h1.Success) return WebUtility.HtmlDecode(h1.Groups[1].Value).Trim();

            return null;
        }

        public static (string? cdnUrl, string? signUrl) ParseFilePage(string html)
        {
            var cdn = Regex.Match(html, @"var\s+jsCDN\s*=\s*""((?:[^""\\]|\\.)*)""");
            var sign = Regex.Match(html, @"var\s+signUrl\s*=\s*""((?:[^""\\]|\\.)*)""");

            return (cdn.Success ? UnescapeJs(cdn.Groups[1].Value) : null,
                    sign.Success ? UnescapeJs(sign.Groups[1].Value) : null);
        }

        /// <summary>
        /// Album ID from "4SqhQUiz", "https://bunkr.cr/a/4SqhQUiz" or any Bunkr mirror's /a/ link.
        /// </summary>
        public static string? ParseAlbumSlug(string? input, bool allowBareId)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            string s = input.Trim();

            var m = Regex.Match(s, @"/a/(?<slug>[A-Za-z0-9_-]+)");
            if (m.Success) return m.Groups["slug"].Value;

            if (allowBareId && Regex.IsMatch(s, @"^[A-Za-z0-9_-]{4,32}$")) return s;

            return null;
        }

        public static bool IsBunkrUrl(string? url)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            string host = uri.Host.ToLowerInvariant();
            return host == FilesDomain || host.EndsWith("." + FilesDomain) ||
                   host == "cdn.cr" || host.EndsWith(".cdn.cr") ||
                   host == AlbumsDomain || host.EndsWith("." + AlbumsDomain);
        }

        // ─── Helpers ──────────────────────────────────────────────────────────────

        private static string BuildListingUrl(string search, int page) =>
            $"https://{AlbumsDomain}/?search={Uri.EscapeDataString(search ?? "")}&mode=broad&per={AlbumsPerListingPage}&sort=latest&page={page}";

        private static string? NextListingUrl(string currentUrl, int currentPage, int totalPages)
        {
            if (currentPage >= totalPages) return null;

            int next = currentPage + 1;
            if (Regex.IsMatch(currentUrl, @"[?&]page=\d+"))
                return Regex.Replace(currentUrl, @"([?&]page=)\d+", "${1}" + next);

            return currentUrl + (currentUrl.Contains('?') ? "&" : "?") + "page=" + next;
        }

        private static DateTime ParseTimestamp(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) &&
                DateTime.TryParseExact(value.Trim(), "HH:mm:ss dd/MM/yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
                return dt;

            return DateTime.MinValue;
        }

        private static string UnescapeJs(string value)
        {
            if (value.IndexOf('\\') < 0) return value;
            try
            {
                return JsonSerializer.Deserialize<string>("\"" + value + "\"") ?? value;
            }
            catch
            {
                return value.Replace("\\/", "/").Replace("\\\"", "\"");
            }
        }

        private async Task<(string? html, HttpStatusCode status)> GetHtmlAsync(string url)
        {
            await _requestGate.WaitAsync();
            try
            {
                using var resp = await _httpClient.GetAsync(url);
                string body = await resp.Content.ReadAsStringAsync();

                if (resp.StatusCode != HttpStatusCode.OK)
                {
                    bool challenge = body.Contains("cf-chl", StringComparison.OrdinalIgnoreCase) ||
                                     body.Contains("Just a moment", StringComparison.OrdinalIgnoreCase);
                    _logger.LogWarning("[Bunkr] HTTP {Status}{Challenge} | {Url}",
                        (int)resp.StatusCode, challenge ? " (Cloudflare challenge)" : "", url);
                    return (null, resp.StatusCode);
                }

                return (body, HttpStatusCode.OK);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Bunkr] Request failed for {Url}: {Msg}", url, ex.Message);
                return (null, HttpStatusCode.ServiceUnavailable);
            }
            finally
            {
                await Task.Delay(RequestGap);
                _requestGate.Release();
            }
        }

        private async Task<string?> GetStringAsync(string url, string accept)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Accept.Clear();
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
                req.Headers.Referrer = new Uri($"https://{FilesDomain}/");

                using var resp = await _httpClient.SendAsync(req);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("[Bunkr] HTTP {Status} | {Url}", (int)resp.StatusCode, url);
                    return null;
                }
                return await resp.Content.ReadAsStringAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Bunkr] Request failed for {Url}: {Msg}", url, ex.Message);
                return null;
            }
        }

        private static HttpClient BuildHttpClient()
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true
            };

            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,*/*;q=0.8");
            return client;
        }
    }
}
