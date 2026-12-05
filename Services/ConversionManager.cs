using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Siphon.Services
{
    public enum ConversionState { Queued, Converting, Completed, Failed, Cancelled }

    public class ConversionJob
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string FileName { get; init; } = string.Empty;
        public bool ForceReencode { get; init; }
        public ConversionState State { get; set; } = ConversionState.Queued;
        public string Status { get; set; } = "Queued";
        public int Percentage { get; set; }
        public TimeSpan Remaining { get; set; }
        public string? Error { get; set; }
        public DateTime AddedAt { get; } = DateTime.UtcNow;
        public CancellationTokenSource Cts { get; } = new();

        public bool IsActive => State == ConversionState.Queued || State == ConversionState.Converting;
    }

    public class ConversionManager : BackgroundService
    {
        private readonly ConcurrentDictionary<string, ConversionJob> _jobs = new();
        private readonly Channel<ConversionJob> _queue = Channel.CreateUnbounded<ConversionJob>();
        private readonly object _lock = new();

        private readonly IVideoConverterService _converter;
        private readonly PreviewGenerator _previewGenerator;
        private readonly ILogger<ConversionManager> _logger;
        private readonly string _pendingDir;
        private readonly string _urlLookupPath;
        private readonly int _maxConcurrent;

        public ConversionManager(IVideoConverterService converter, PreviewGenerator previewGenerator, ILogger<ConversionManager> logger,
            IWebHostEnvironment env, IConfiguration config)
        {
            _converter = converter;
            _previewGenerator = previewGenerator;
            _logger = logger;
            _pendingDir = Path.Combine(env.WebRootPath, "Pending");
            _urlLookupPath = Path.Combine(env.WebRootPath, "Lookups", "PendingFileURLs.json");
            _maxConcurrent = Math.Max(1, config.GetValue("Conversion:MaxConcurrent", 1));
        }

        public List<ConversionJob> GetJobs() => _jobs.Values.OrderBy(j => j.AddedAt).ToList();

        public bool IsBusy(string fileName) => _jobs.Values.Any(j => j.IsActive && j.FileName == fileName);

        public bool Enqueue(string fileName, bool forceReencode = false)
        {
            lock (_lock)
            {
                if (IsBusy(fileName) || !File.Exists(Path.Combine(_pendingDir, fileName))) return false;

                // Replace any old finished job for the same file
                foreach (var old in _jobs.Values.Where(j => j.FileName == fileName).ToList())
                {
                    _jobs.TryRemove(old.Id, out _);
                }

                var job = new ConversionJob { FileName = fileName, ForceReencode = forceReencode };
                _jobs[job.Id] = job;
                _queue.Writer.TryWrite(job);
                return true;
            }
        }

        public void Cancel(string id)
        {
            lock (_lock)
            {
                if (!_jobs.TryGetValue(id, out var job) || !job.IsActive) return;

                job.Cts.Cancel();

                if (job.State == ConversionState.Queued) MarkCancelled(job);
                else job.Status = "Cancelling...";
            }
        }

        public void Retry(string id)
        {
            if (_jobs.TryGetValue(id, out var job) && !job.IsActive) Enqueue(job.FileName, job.ForceReencode);
        }

        public void ClearFinished()
        {
            foreach (var job in _jobs.Values.Where(j => !j.IsActive).ToList())
            {
                _jobs.TryRemove(job.Id, out _);
            }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            CleanupLeftovers();

            var workers = Enumerable.Range(0, _maxConcurrent).Select(_ => Task.Run(async () =>
            {
                await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
                {
                    await RunJob(job, stoppingToken);
                }
            }, stoppingToken));

            await Task.WhenAll(workers);
        }

        private async Task RunJob(ConversionJob job, CancellationToken stoppingToken)
        {
            lock (_lock)
            {
                if (job.State != ConversionState.Queued) return; // cancelled while waiting
                job.State = ConversionState.Converting;
                job.Status = "Starting...";
            }

            string inputPath = Path.Combine(_pendingDir, job.FileName);
            string stagedPath = Path.Combine(_pendingDir, $"{job.Id}.converting");

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token, stoppingToken);

            try
            {
                // Don't swap the file out while previews are still being read from it
                while (_previewGenerator.IsProcessing(inputPath))
                {
                    job.Status = "Waiting for preview to finish...";
                    await Task.Delay(1000, linked.Token);
                }

                var progress = new InlineProgress(p =>
                {
                    job.Status = p.Status;
                    job.Percentage = p.Percentage;
                    job.Remaining = p.EstimatedRemaining;
                });

                var result = await _converter.ConvertVideoAsync(inputPath, stagedPath, job.ForceReencode, progress, linked.Token);
                linked.Token.ThrowIfCancellationRequested();

                if (!result.Success) throw new InvalidOperationException(result.Error);

                string finalPath = Publish(inputPath, stagedPath);

                job.Percentage = 100;
                job.Remaining = TimeSpan.Zero;
                job.Status = $"Completed: {Path.GetFileName(finalPath)}";
                job.State = ConversionState.Completed;
                _logger.LogInformation($"[Convert] Completed: {job.FileName} -> {Path.GetFileName(finalPath)}");

                _previewGenerator.QueueGeneration(finalPath);
            }
            catch (OperationCanceledException)
            {
                MarkCancelled(job);
            }
            catch (Exception ex)
            {
                job.Error = ex.Message;
                job.Status = "Failed";
                job.State = ConversionState.Failed;
                _logger.LogError(ex, $"[Convert] Failed: {job.FileName}");
            }
            finally
            {
                try { File.Delete(stagedPath); } catch { }
            }
        }

        // Moves the verified output into place. The original is only removed once this succeeds.
        private string Publish(string inputPath, string stagedPath)
        {
            lock (_lock)
            {
                if (!File.Exists(inputPath)) throw new FileNotFoundException("Original file was removed during conversion");

                string baseName = Path.GetFileNameWithoutExtension(inputPath);
                string finalPath = Path.Combine(_pendingDir, baseName + ".mp4");
                bool inPlace = Path.GetExtension(inputPath).Equals(".mp4", StringComparison.Ordinal);

                if (inPlace)
                {
                    finalPath = inputPath;
                }
                else
                {
                    for (int i = 1; File.Exists(finalPath); i++)
                    {
                        finalPath = Path.Combine(_pendingDir, $"{baseName} (converted {i}).mp4");
                    }
                }

                File.Move(stagedPath, finalPath, true);
                if (!inPlace) File.Delete(inputPath);

                // Old previews belong to the old file, so remove them and let them regenerate
                string finalBase = Path.Combine(_pendingDir, Path.GetFileNameWithoutExtension(finalPath));
                foreach (var suffix in new[] { "_preview.jpg", "_preview.mp4", ".json" })
                {
                    try { File.Delete(finalBase + suffix); } catch { }
                }

                CopyUrlLookup(baseName, Path.GetFileNameWithoutExtension(finalPath));
                return finalPath;
            }
        }

        // Keeps the "downloaded from" URL attached if the file had to be renamed
        private void CopyUrlLookup(string oldBase, string newBase)
        {
            if (oldBase == newBase || !File.Exists(_urlLookupPath)) return;

            try
            {
                var lookup = JsonHandler.DeserializeJsonFile<PendingVideoUrlContainer>(_urlLookupPath);
                var key = lookup.Urls.Keys.FirstOrDefault(k => Clean(k) == Clean(oldBase));
                if (key == null) return;

                lookup.Urls[newBase] = lookup.Urls[key];
                JsonHandler.SerializeJsonFile(_urlLookupPath, lookup);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"[Convert] Could not update URL lookup for {newBase}: {ex.Message}");
            }

            static string Clean(string value) => new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        }

        // Temp files left behind if the app was stopped mid-conversion
        private void CleanupLeftovers()
        {
            if (!Directory.Exists(_pendingDir)) return;

            foreach (var file in Directory.GetFiles(_pendingDir, "*.converting"))
            {
                try { File.Delete(file); } catch { }
            }
        }

        private static void MarkCancelled(ConversionJob job)
        {
            job.Status = "Cancelled";
            job.State = ConversionState.Cancelled;
        }

        private class InlineProgress : IProgress<ConversionProgress>
        {
            private readonly Action<ConversionProgress> _action;
            public InlineProgress(Action<ConversionProgress> action) => _action = action;
            public void Report(ConversionProgress value) => _action(value);
        }
    }
}