using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Siphon.Services;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace Siphon.Pages
{
    public class PendingFile
    {
        public string Name { get; set; }
        public string OriginalVideoUrl { get; set; }
        public string PreviewVideoUrl { get; set; }
        public string ThumbPath { get; set; }
        public string FullPath { get; set; }
        public bool IsProcessing { get; set; }
        public List<int> VolumeData { get; set; } = new();
        public string downloadedURL { get; set; }
        public double videoLenghtSeconds { get; set; }
        public ConversionJob Conversion { get; set; }
    }

    public enum PendingEntryType { Video, Preview, Data, Downloading, Temporary, Other }

    public class PendingEntry
    {
        public string Name { get; set; }
        public long Size { get; set; }
        public DateTime Modified { get; set; }
        public PendingEntryType Type { get; set; }
        public ConversionJob Conversion { get; set; }

        public bool IsHelper => Type == PendingEntryType.Preview || Type == PendingEntryType.Data || Type == PendingEntryType.Temporary;

        public string SizeText
        {
            get
            {
                string[] units = { "B", "KB", "MB", "GB", "TB" };
                double size = Size;
                int unit = 0;
                while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
                return $"{size:0.##} {units[unit]}";
            }
        }
    }

    // Antiforgery is left on: the forms on this page include the token automatically,
    // and it stops other websites from triggering deletes.
    public class PendingModel : PageModel
    {
        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mkv", ".webm", ".mov", ".avi", ".flv", ".m4v", ".ts", ".m2ts", ".wmv", ".mpg", ".mpeg", ".3gp"
        };

        private readonly IWebHostEnvironment _env;
        private readonly PreviewGenerator _previewGenerator;
        private readonly UserService _userService;
        private readonly ILogger<PendingModel> _logger;
        private readonly ArchiverService _archiverService;
        private readonly ConversionManager _conversions;

        // Files currently being moved by an approval (hidden from the lists until done)
        private static readonly ConcurrentDictionary<string, bool> movingFiles = new();

        public PendingModel(IWebHostEnvironment env, PreviewGenerator previewGenerator, UserService userService, ILogger<PendingModel> logger, ArchiverService archiverService, ConversionManager conversions)
        {
            _env = env;
            _previewGenerator = previewGenerator;
            _userService = userService;
            _logger = logger;
            _archiverService = archiverService;
            _conversions = conversions;
        }

        public List<PendingFile> Files { get; set; } = new();
        public List<PendingEntry> AllFiles { get; set; } = new();
        public List<ConversionJob> Jobs { get; set; } = new();
        public string Signature { get; set; }

        // List to hold our approval options
        public List<string> ApprovalDirectories { get; set; } = new();

        [TempData]
        public string Message { get; set; }

        private string PendingDir => Path.Combine(_env.WebRootPath, "Pending");

        public async Task OnGetAsync()
        {
            Directory.CreateDirectory(PendingDir);
            LoadApprovalDirectories();
            Jobs = _conversions.GetJobs();
            await LoadFiles();
            AllFiles = ScanPendingDir();
            Signature = BuildSignature(AllFiles);
        }

        // Polled by the page to update the progress bars
        public IActionResult OnGetStatus()
        {
            Directory.CreateDirectory(PendingDir);
            var entries = ScanPendingDir();

            return new JsonResult(new
            {
                signature = BuildSignature(entries),
                jobs = _conversions.GetJobs().Select(j => new
                {
                    id = j.Id,
                    fileName = j.FileName,
                    state = j.State.ToString(),
                    status = j.Status,
                    percentage = j.Percentage,
                    remaining = FormatRemaining(j.Remaining)
                })
            });
        }

        // Updated handler accepts targetDir
        public IActionResult OnPostApprove(string fileName, string targetDir)
        {
            LoadApprovalDirectories();

            if (ResolvePendingPath(fileName) == null) return Back("File not found.");
            if (_conversions.IsBusy(fileName)) return Back("That file is being converted. Wait for it to finish or cancel it.");
            if (string.IsNullOrEmpty(targetDir)) targetDir = "Approved";
            if (targetDir != "Approved" && !ApprovalDirectories.Contains(targetDir)) return Back("Unknown target folder.");
            if (!movingFiles.TryAdd(fileName, true)) return Back(null);

            // Look the URL up now, while the request is still alive
            string url = GetDownloadedFileUrl(fileName);

            // Run the file operations in a background thread
            Task.Run(() =>
            {
                try
                {
                    MoveFile(fileName, targetDir);
                    if (url != null) _archiverService.ArchiveDownload(url);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Failed to approve {fileName}");
                }
                finally
                {
                    movingFiles.TryRemove(fileName, out _);
                }
            });

            // Return immediately. The user sees the page refresh instantly.
            return Back(null);
        }

        public IActionResult OnPostDeny(string fileName)
        {
            if (ResolvePendingPath(fileName) == null) return Back("File not found.");
            if (_conversions.IsBusy(fileName)) return Back("That file is being converted. Cancel the conversion first.");

            return Back(DeleteFile(fileName) ? null : $"Could not delete {fileName}.");
        }

        public IActionResult OnPostConvertFiles(List<string> files, bool all, bool force, string tab)
        {
            var videos = ScanPendingDir()
                .Where(e => e.Type == PendingEntryType.Video && (all || files.Contains(e.Name)))
                .ToList();

            int queued = videos.Count(v => !movingFiles.ContainsKey(v.Name) && _conversions.Enqueue(v.Name, force));

            return Back(queued == 0 ? "Nothing new to convert." : $"Queued {queued} file(s) for conversion.", tab);
        }

        public IActionResult OnPostDeleteFiles(List<string> files, bool all, string tab)
        {
            // "Delete all" leaves unfinished downloads and temp files alone; they can still be selected by hand
            var targets = ScanPendingDir()
                .Where(e => all
                    ? e.Type != PendingEntryType.Downloading && e.Type != PendingEntryType.Temporary
                    : files.Contains(e.Name))
                .OrderByDescending(e => e.Type == PendingEntryType.Video)
                .ToList();

            int deleted = 0, skipped = 0;

            foreach (var entry in targets)
            {
                if (_conversions.IsBusy(entry.Name) || IsActiveTempFile(entry.Name) || movingFiles.ContainsKey(entry.Name))
                {
                    skipped++;
                    continue;
                }

                // May already be gone if it was removed along with its video
                if (!System.IO.File.Exists(Path.Combine(PendingDir, entry.Name)) || DeleteFile(entry.Name)) deleted++;
                else skipped++;
            }

            return Back($"Deleted {deleted} file(s)." + (skipped > 0 ? $" Skipped {skipped} that are in use." : ""), tab);
        }

        public IActionResult OnGetDownload(string fileName)
        {
            var path = ResolvePendingPath(fileName);
            if (path == null) return NotFound();

            return new PhysicalFileResult(path, "application/octet-stream")
            {
                FileDownloadName = fileName,
                EnableRangeProcessing = true
            };
        }

        public async Task<IActionResult> OnPostDownloadFilesAsync(List<string> files, bool all, string tab)
        {
            var targets = ScanPendingDir()
                .Where(e => e.Type != PendingEntryType.Temporary && (all ? e.Type != PendingEntryType.Downloading : files.Contains(e.Name)))
                .ToList();

            if (targets.Count == 0) return Back("Nothing to download.", tab);
            if (targets.Count == 1) return OnGetDownload(targets[0].Name);

            // Stream the zip straight to the browser, so no extra disk space is needed
            var bodyControl = HttpContext.Features.Get<IHttpBodyControlFeature>();
            if (bodyControl != null) bodyControl.AllowSynchronousIO = true;

            Response.ContentType = "application/zip";
            Response.Headers["Content-Disposition"] = $"attachment; filename=\"pending_{DateTime.Now:yyyyMMdd_HHmmss}.zip\"";

            try
            {
                using var zip = new ZipArchive(Response.Body, ZipArchiveMode.Create, leaveOpen: true);

                foreach (var target in targets)
                {
                    var path = ResolvePendingPath(target.Name);
                    if (path == null) continue;

                    using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var entry = zip.CreateEntry(target.Name, CompressionLevel.NoCompression); // video doesn't compress
                    using var destination = entry.Open();
                    await source.CopyToAsync(destination, HttpContext.RequestAborted);
                }
            }
            catch (Exception ex)
            {
                // Abort so the browser reports a failed download instead of saving a broken zip
                _logger.LogWarning($"Zip download did not complete: {ex.Message}");
                HttpContext.Abort();
            }

            return new EmptyResult();
        }

        public IActionResult OnPostCancelConversion(string id, string tab)
        {
            _conversions.Cancel(id);
            return Back(null, tab);
        }

        public IActionResult OnPostRetryConversion(string id, string tab)
        {
            _conversions.Retry(id);
            return Back(null, tab);
        }

        public IActionResult OnPostClearConversions(string tab)
        {
            _conversions.ClearFinished();
            return Back(null, tab);
        }

        public static string FormatRemaining(TimeSpan remaining)
        {
            if (remaining <= TimeSpan.Zero) return "";
            return remaining.TotalHours >= 1
                ? $"{(int)remaining.TotalHours}h {remaining.Minutes}m left"
                : $"{remaining.Minutes}m {remaining.Seconds}s left";
        }

        private IActionResult Back(string message, string tab = null)
        {
            Message = message;
            return RedirectToPage("/Pending", new { tab });
        }

        // Only allows plain file names that exist directly inside the Pending folder
        private string ResolvePendingPath(string fileName)
        {
            if (string.IsNullOrEmpty(fileName) || fileName != Path.GetFileName(fileName)) return null;

            var path = Path.Combine(PendingDir, fileName);
            return System.IO.File.Exists(path) ? path : null;
        }

        private List<PendingEntry> ScanPendingDir()
        {
            if (!Directory.Exists(PendingDir)) return new();

            var jobs = _conversions.GetJobs();
            var infos = new DirectoryInfo(PendingDir).GetFiles();
            var videoBases = infos
                .Where(f => VideoExtensions.Contains(f.Extension) && !f.Name.EndsWith("_preview.mp4", StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.GetFileNameWithoutExtension(f.Name))
                .ToHashSet();

            var entries = new List<PendingEntry>();

            foreach (var info in infos.OrderByDescending(f => f.CreationTime))
            {
                try
                {
                    entries.Add(new PendingEntry
                    {
                        Name = info.Name,
                        Size = info.Length,
                        Modified = info.LastWriteTime,
                        Type = Classify(info.Name, videoBases),
                        Conversion = jobs.FirstOrDefault(j => j.FileName == info.Name && j.IsActive)
                    });
                }
                catch (IOException) { /* file vanished while scanning */ }
            }

            return entries;
        }

        private static PendingEntryType Classify(string name, HashSet<string> videoBases)
        {
            string ext = Path.GetExtension(name).ToLowerInvariant();

            if (ext == ".converting" || ext == ".generating") return PendingEntryType.Temporary;
            if (ext == ".part" || ext == ".ytdl" || ext == ".temp" || name.Contains(".part")) return PendingEntryType.Downloading;
            if (name.EndsWith("_preview.mp4", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_preview.jpg", StringComparison.OrdinalIgnoreCase)) return PendingEntryType.Preview;
            if (ext == ".json" && videoBases.Contains(Path.GetFileNameWithoutExtension(name))) return PendingEntryType.Data;
            if (VideoExtensions.Contains(ext)) return PendingEntryType.Video;

            return PendingEntryType.Other;
        }

        // Changes whenever the page needs to reload to show something new
        private string BuildSignature(List<PendingEntry> entries)
        {
            var files = entries
                .Where(e => e.Type != PendingEntryType.Temporary)
                .Select(e => e.Name + (_previewGenerator.IsProcessing(Path.Combine(PendingDir, e.Name)) ? "*" : ""))
                .OrderBy(n => n, StringComparer.Ordinal);

            var jobs = _conversions.GetJobs().Select(j => j.Id + j.State);

            var text = string.Join("|", files.Concat(jobs));
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        }

        private bool IsActiveTempFile(string name)
        {
            if (name.EndsWith(".converting")) return _conversions.GetJobs().Any(j => j.IsActive);

            if (name.EndsWith(".generating"))
            {
                return DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(Path.Combine(PendingDir, name)) < TimeSpan.FromMinutes(10);
            }

            return false;
        }

        private void LoadApprovalDirectories()
        {
            // Always add the default
            ApprovalDirectories.Add(_userService.GetDefaultApprovedDirName());

            var configPath = Path.Combine(Directory.GetCurrentDirectory(), "Config", "extra_dirs.json");
            if (System.IO.File.Exists(configPath))
            {
                try
                {
                    var json = System.IO.File.ReadAllText(configPath);
                    var extras = JsonSerializer.Deserialize<List<string>>(json);
                    if (extras != null)
                    {
                        // Prefix them so we know they go into "Extra_Approved"
                        ApprovalDirectories.AddRange(extras.Select(d => $"Extra_Approved/{d}"));
                    }
                }
                catch { }
            }
        }

        private async Task LoadFiles()
        {
            var dirInfo = new DirectoryInfo(PendingDir);
            var files = dirInfo.GetFiles("*.mp4")
                               .Where(f => !f.Name.EndsWith("_preview.mp4"))
                               .OrderByDescending(f => f.CreationTime);

            bool heatmap = _userService.GetGenerateHeatmapStatus();

            foreach (var file in files)
            {
                if (movingFiles.ContainsKey(file.Name)) continue;

                string baseName = Path.GetFileNameWithoutExtension(file.Name);
                string thumbName = baseName + "_preview.jpg";
                string previewName = baseName + "_preview.mp4";
                string thumbPath = Path.Combine(PendingDir, thumbName);
                string previewPath = Path.Combine(PendingDir, previewName);
                string jsonPath = Path.Combine(PendingDir, baseName + ".json");

                List<int> volumeData = new();
                if (heatmap && System.IO.File.Exists(jsonPath))
                {
                    try
                    {
                        var jsonContent = System.IO.File.ReadAllText(jsonPath);
                        volumeData = JsonSerializer.Deserialize<List<int>>(jsonContent) ?? new();
                    }
                    catch { /* ignore read errors */ }
                }

                var conversion = Jobs.FirstOrDefault(j => j.FileName == file.Name && j.IsActive);
                bool isProcessing = _previewGenerator.IsProcessing(file.FullName);
                bool assetsMissing = !System.IO.File.Exists(thumbPath) || !System.IO.File.Exists(previewPath)
                                     || (heatmap && !System.IO.File.Exists(jsonPath));

                if (assetsMissing && !isProcessing && conversion == null && !file.Name.Contains(".part"))
                {
                    _previewGenerator.QueueGeneration(file.FullName);
                    isProcessing = true;
                }

                // Names can contain characters like # or ? which must be escaped in URLs
                Files.Add(new PendingFile
                {
                    Name = file.Name,
                    FullPath = file.FullName,
                    OriginalVideoUrl = $"/Pending/{Uri.EscapeDataString(file.Name)}",
                    PreviewVideoUrl = $"/Pending/{Uri.EscapeDataString(previewName)}",
                    ThumbPath = $"/Pending/{Uri.EscapeDataString(thumbName)}",
                    IsProcessing = isProcessing,
                    VolumeData = volumeData,
                    downloadedURL = GetDownloadedFileUrl(file.Name),
                    videoLenghtSeconds = await GetVideoDuration(file.FullName),
                    Conversion = conversion
                });
            }
        }

        private async Task<double> GetVideoDuration(string filePath)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "ffprobe",
                // This command returns ONLY the duration in seconds (e.g., 12.500000)
                Arguments = $"-v quiet -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{filePath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true
            };

            using var process = Process.Start(startInfo);
            string output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
            {
                return seconds;
            }

            return 0;
        }

        private string GetDownloadedFileUrl(string fileName)
        {
            // 1. Get the base name
            string baseName = Path.GetFileNameWithoutExtension(fileName);

            // 2. Define a local helper to "normalize" strings
            //    This keeps ONLY letters and numbers and converts to lowercase.
            //    Example: "My Video (2023)" -> "myvideo2023"
            //    Example: "My.Video.2023"   -> "myvideo2023"
            string CleanString(string input)
            {
                if (string.IsNullOrEmpty(input)) return string.Empty;
                // precise filtering: only keep letters or digits
                return new string(input.Where(c => char.IsLetterOrDigit(c)).ToArray()).ToLowerInvariant();
            }

            // 3. Prepare our search term
            string targetCleaned = CleanString(baseName);

            // 4. Load the file
            string pendingURLFile = Path.Combine(_env.WebRootPath, "Lookups", "PendingFileURLs.json");
            _logger.LogDebug($"Looking for url for {baseName} (Normalized: {targetCleaned})");

            if (!System.IO.File.Exists(pendingURLFile))
            {
                _logger.LogDebug($"Pending URL File does not exist");
                return null;
            }

            try
            {
                // 5. Check matches
                var pendingFileURLS = JsonHandler.DeserializeJsonFile<PendingVideoUrlContainer>(pendingURLFile);

                // We look for the FIRST key in the dictionary where the cleaned version matches our target
                string matchedKey = pendingFileURLS.Urls.Keys
                                    .FirstOrDefault(k => CleanString(k) == targetCleaned);

                if (matchedKey != null) return pendingFileURLS.Urls[matchedKey];
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Could not read pending URL file: {ex.Message}");
            }

            return null;
        }

        private void MoveFile(string fileName, string targetFolder)
        {
            var srcPath = Path.Combine(PendingDir, fileName);
            // Construct destination based on whether it is a root folder or nested
            var destPath = Path.Combine(_env.WebRootPath, targetFolder, fileName);

            // Ensure target dir exists (just in case)
            var destDir = Path.GetDirectoryName(destPath);
            if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir);

            if (System.IO.File.Exists(srcPath))
            {
                if (System.IO.File.Exists(destPath))
                {
                    // Add a timestamp so the existing approved file is not overwritten
                    string name = Path.GetFileNameWithoutExtension(destPath);
                    string ext = Path.GetExtension(destPath);
                    destPath = Path.Combine(destDir, $"{name}_{DateTime.Now:yyyyMMddHHmmssfff}{ext}");
                }
                System.IO.File.Move(srcPath, destPath);
                CleanupExtras(srcPath);
            }
        }

        private bool DeleteFile(string fileName)
        {
            var path = ResolvePendingPath(fileName);
            if (path == null) return false;

            bool isVideo = VideoExtensions.Contains(Path.GetExtension(fileName)) && !fileName.EndsWith("_preview.mp4");
            string url = isVideo ? GetDownloadedFileUrl(fileName) : null;

            try
            {
                System.IO.File.Delete(path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Could not delete {fileName}: {ex.Message}");
                return false;
            }

            if (isVideo) CleanupExtras(path);

            if (url != null)
            {
                try { _archiverService.RemoveDownloadArchive(url); }
                catch (Exception ex) { _logger.LogWarning($"Could not remove archive entry for {fileName}: {ex.Message}"); }
            }

            return true;
        }

        private void CleanupExtras(string originalPath)
        {
            var dir = Path.GetDirectoryName(originalPath);
            var baseName = Path.GetFileNameWithoutExtension(originalPath);

            // Keep the previews if another video with the same name still uses them
            if (VideoExtensions.Any(ext => System.IO.File.Exists(Path.Combine(dir, baseName + ext)))) return;

            foreach (var suffix in new[] { "_preview.jpg", "_preview.mp4", ".json" })
            {
                try { System.IO.File.Delete(Path.Combine(dir, baseName + suffix)); } catch { }
            }
        }
    }
}