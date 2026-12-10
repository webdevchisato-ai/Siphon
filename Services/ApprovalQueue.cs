using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Siphon.Services
{
    public class ApprovalStatus
    {
        public int Total { get; set; }
        public int Completed { get; set; }
        public int Failed { get; set; }
        public int InFlight { get; set; }
        public List<string> Failures { get; set; } = new();
    }

    public class ApprovalQueue : BackgroundService
    {
        // Simultaneous moves. Keep this low: with separate volumes a move is a full copy.
        private const int Workers = 2;

        private static readonly string[] VideoExtensions =
            { ".mp4", ".mkv", ".webm", ".mov", ".avi", ".flv", ".m4v", ".ts", ".m2ts", ".wmv", ".mpg", ".mpeg", ".3gp" };

        private record ApprovalRequest(string FileName, string TargetFolder, string Url);

        private readonly Channel<ApprovalRequest> _channel = Channel.CreateUnbounded<ApprovalRequest>();
        private readonly ConcurrentDictionary<string, bool> _moving = new();
        private readonly List<string> _failures = new();
        private readonly object _failureLock = new();

        private readonly IWebHostEnvironment _env;
        private readonly ArchiverService _archiver;
        private readonly PreviewGenerator _previews;
        private readonly ILogger<ApprovalQueue> _logger;

        private int _total, _completed, _failed, _inFlight;

        public ApprovalQueue(IWebHostEnvironment env, ArchiverService archiver, PreviewGenerator previews, ILogger<ApprovalQueue> logger)
        {
            _env = env;
            _archiver = archiver;
            _previews = previews;
            _logger = logger;
        }

        private string PendingDir => Path.Combine(_env.WebRootPath, "Pending");

        public bool IsMoving(string fileName) => _moving.ContainsKey(fileName);

        public bool Enqueue(string fileName, string targetFolder, string url)
        {
            if (!_moving.TryAdd(fileName, true)) return false;

            if (Interlocked.Increment(ref _inFlight) == 1)
            {
                // First file of a fresh batch: reset the counters and the old failure list
                _total = _completed = _failed = 0;
                ClearFailures();
            }

            Interlocked.Increment(ref _total);
            _channel.Writer.TryWrite(new ApprovalRequest(fileName, targetFolder, url));
            return true;
        }

        public ApprovalStatus GetStatus()
        {
            lock (_failureLock)
            {
                return new ApprovalStatus
                {
                    Total = _total,
                    Completed = _completed,
                    Failed = _failed,
                    InFlight = _inFlight,
                    Failures = _failures.ToList()
                };
            }
        }

        public void ClearFailures()
        {
            lock (_failureLock) _failures.Clear();
        }

        private void AddFailure(string message)
        {
            lock (_failureLock)
            {
                if (_failures.Count < 50) _failures.Add(message);
            }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            RecoverStaging();

            var workers = Enumerable.Range(0, Workers).Select(_ => Task.Run(() => WorkerLoop(stoppingToken), stoppingToken));
            await Task.WhenAll(workers);
        }

        private async Task WorkerLoop(CancellationToken token)
        {
            try
            {
                await foreach (var request in _channel.Reader.ReadAllAsync(token))
                {
                    try
                    {
                        await ProcessAsync(request, token);
                        Interlocked.Increment(ref _completed);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref _failed);
                        _logger.LogError(ex, $"Failed to approve {request.FileName}");
                        AddFailure($"{request.FileName}: {ex.Message}");
                    }
                    finally
                    {
                        _moving.TryRemove(request.FileName, out _);
                        Interlocked.Decrement(ref _inFlight);
                    }
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
        }

        private async Task ProcessAsync(ApprovalRequest request, CancellationToken token)
        {
            var src = Path.Combine(PendingDir, request.FileName);
            if (!File.Exists(src)) throw new FileNotFoundException("The file is no longer in Pending.");

            // A preview may still be generating. Moving now would leave stray preview files behind.
            for (int i = 0; i < 60 && _previews.IsProcessing(src); i++)
                await Task.Delay(1000, token);

            var destDir = Path.Combine(_env.WebRootPath, request.TargetFolder);
            string finalPath;
            for (int attempt = 1; ; attempt++)
            {
                try { finalPath = MoveSafely(src, destDir, request.FileName); break; }
                catch (IOException) when (attempt < 3) { await Task.Delay(500 * attempt, token); }
            }

            CleanupExtras(src);
            _logger.LogInformation($"Approved {request.FileName} -> {finalPath}");

            // Archive after the move succeeded, one at a time from this queue (no SQLite contention)
            if (request.Url != null)
            {
                try { _archiver.ArchiveDownload(request.Url); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, $"Moved {request.FileName} but could not archive {request.Url}");
                    AddFailure($"{request.FileName}: moved, but could not be archived ({ex.Message})");
                }
            }
        }

        // Stage inside the destination folder, then rename into place. Nothing half-copied ever
        // appears under its final name, and the source is only removed once the copy is complete.
        private string MoveSafely(string src, string destDir, string fileName)
        {
            Directory.CreateDirectory(destDir);
            var stagingDir = Path.Combine(destDir, ".incoming");
            Directory.CreateDirectory(stagingDir);

            var staged = Path.Combine(stagingDir, $"{Guid.NewGuid().ToString("N")[..8]}~{fileName}");
            try
            {
                // Same volume: instant rename. Different volume: .NET copies, then deletes the source.
                File.Move(src, staged);
                return Publish(staged, destDir, fileName);
            }
            catch
            {
                if (File.Exists(src)) { try { File.Delete(staged); } catch { } }          // source intact: drop the partial copy
                else if (File.Exists(staged)) { try { File.Move(staged, src); } catch { } } // source gone: put the full copy back
                throw;
            }
        }

        // Collision-safe final rename (never overwrites an existing approved file)
        private static string Publish(string staged, string destDir, string fileName)
        {
            var name = Path.GetFileNameWithoutExtension(fileName);
            var ext = Path.GetExtension(fileName);

            for (int i = 0; i < 100; i++)
            {
                var candidate = Path.Combine(destDir, i == 0
                    ? fileName
                    : $"{name}_{DateTime.Now:yyyyMMddHHmmssfff}{(i > 1 ? "_" + i : "")}{ext}");
                try
                {
                    File.Move(staged, candidate, overwrite: false);
                    return candidate;
                }
                catch (IOException) when (File.Exists(candidate)) { /* name taken, try the next */ }
            }

            throw new IOException($"Could not find a free file name for {fileName}.");
        }

        private void CleanupExtras(string originalPath)
        {
            var dir = Path.GetDirectoryName(originalPath);
            var baseName = Path.GetFileNameWithoutExtension(originalPath);

            // Keep the previews if another video with the same name still uses them
            if (VideoExtensions.Any(ext => File.Exists(Path.Combine(dir, baseName + ext)))) return;

            foreach (var suffix in new[] { "_preview.jpg", "_preview.mp4", ".json" })
            {
                try { File.Delete(Path.Combine(dir, baseName + suffix)); } catch { }
            }
        }

        // After a crash or restart, deal with anything left in a staging folder
        private void RecoverStaging()
        {
            try
            {
                var roots = new List<string> { Path.Combine(_env.WebRootPath, "Approved") };
                var extra = Path.Combine(_env.WebRootPath, "Extra_Approved");
                if (Directory.Exists(extra)) roots.AddRange(Directory.GetDirectories(extra));

                foreach (var root in roots)
                {
                    var staging = Path.Combine(root, ".incoming");
                    if (!Directory.Exists(staging)) continue;

                    foreach (var staged in Directory.GetFiles(staging))
                    {
                        try
                        {
                            var original = Path.GetFileName(staged);
                            original = original[(original.IndexOf('~') + 1)..];

                            if (File.Exists(Path.Combine(PendingDir, original)))
                            {
                                File.Delete(staged); // source still exists, so this was an unfinished copy
                            }
                            else
                            {
                                var published = Publish(staged, root, original); // source gone, so the copy was complete
                                _logger.LogWarning($"Recovered interrupted approval: {published}");
                            }
                        }
                        catch (Exception ex) { _logger.LogWarning(ex, $"Could not recover {staged}"); }
                    }
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Staging recovery failed"); }
        }
    }
}
