using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Siphon.Services
{
    public interface IVideoConverterService
    {
        Task<ConversionResult> ConvertVideoAsync(string inputPath, string outputPath, CancellationToken ct = default);
        Task<ConversionResult> ConvertVideoAsync(string inputPath, string outputPath, bool forceReencode, IProgress<ConversionProgress>? progress, CancellationToken ct = default);
        Task<List<ConversionProgress>> GetConversionProgressAsync(string outputPath);
    }

    public class VideoConverterService : IVideoConverterService
    {
        // Kill ffmpeg if it makes no progress for this long
        private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(10);

        private readonly ILogger<VideoConverterService> _logger;
        private readonly ConcurrentDictionary<string, ConversionProgress> _progress = new();

        public VideoConverterService(ILogger<VideoConverterService> logger)
        {
            _logger = logger;
        }

        public Task<ConversionResult> ConvertVideoAsync(string inputPath, string outputPath, CancellationToken ct = default)
            => ConvertVideoAsync(inputPath, outputPath, false, null, ct);

        public async Task<ConversionResult> ConvertVideoAsync(string inputPath, string outputPath, bool forceReencode, IProgress<ConversionProgress>? progress, CancellationToken ct = default)
        {
            string? tempPath = null;

            try
            {
                // Validate input file exists
                if (!File.Exists(inputPath) || new FileInfo(inputPath).Length == 0)
                {
                    return Fail("Input file not found or empty");
                }

                // Ensure output directory exists
                var outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
                Directory.CreateDirectory(outputDir);

                var source = await ProbeAsync(inputPath, ct);
                if (source == null) return Fail("File could not be read (corrupt or incomplete)");
                if (source.VideoCodec == null) return Fail("No video stream found");

                // Always write to a temp file, so a failed run never leaves a broken output behind
                tempPath = Path.Combine(outputDir, $"{Guid.NewGuid():N}.converting");

                string lastError = "Unknown error";

                foreach (var attempt in BuildAttempts(source, forceReencode))
                {
                    ct.ThrowIfCancellationRequested();
                    TryDelete(tempPath);

                    _logger.LogInformation($"[Convert] {attempt.Name}: {Path.GetFileName(inputPath)}");

                    var (exitCode, error) = await RunFfmpegAsync(attempt, inputPath, tempPath, outputPath, source.Duration, progress, ct);

                    if (exitCode == 0)
                    {
                        error = await VerifyAsync(tempPath, source.Duration, ct);
                        if (error == null)
                        {
                            File.Move(tempPath, outputPath, true);
                            return new ConversionResult
                            {
                                Success = true,
                                OutputPath = outputPath,
                                Duration = TimeSpan.FromSeconds(source.Duration)
                            };
                        }
                    }

                    lastError = error ?? $"ffmpeg exited with code {exitCode}";
                    _logger.LogWarning($"[Convert] {attempt.Name} failed for {Path.GetFileName(inputPath)}: {lastError}");
                }

                return Fail(lastError);
            }
            catch (OperationCanceledException)
            {
                return Fail("Cancelled");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during video conversion");
                return Fail(ex.Message);
            }
            finally
            {
                if (tempPath != null) TryDelete(tempPath);
                _progress.TryRemove(outputPath, out _);
            }
        }

        public Task<List<ConversionProgress>> GetConversionProgressAsync(string outputPath)
        {
            var list = new List<ConversionProgress>();
            if (_progress.TryGetValue(outputPath, out var current)) list.Add(current);
            return Task.FromResult(list);
        }

        private record Attempt(string Name, string[] InputArgs, string[] CodecArgs);

        private record MediaInfo(double Duration, string? VideoCodec, string? PixelFormat, List<string> AudioCodecs);

        private static IEnumerable<Attempt> BuildAttempts(MediaInfo info, bool forceReencode)
        {
            bool videoOk = info.VideoCodec == "h264" && (info.PixelFormat == "yuv420p" || info.PixelFormat == "yuvj420p");
            bool audioOk = info.AudioCodecs.All(c => c == "aac");

            string[] audio = { "-c:a", "aac", "-b:a", "160k" };
            string[] video =
            {
                "-c:v", "libx264", "-preset", "fast", "-crf", "23", "-pix_fmt", "yuv420p",
                "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2" // libx264 needs even dimensions
            };

            // 1. Fast path: video is already web friendly, so copy it without quality loss
            if (videoOk && !forceReencode)
            {
                yield return new Attempt(audioOk ? "Remuxing" : "Converting audio", Array.Empty<string>(),
                    new[] { "-c:v", "copy" }.Concat(audioOk ? new[] { "-c:a", "copy" } : audio).ToArray());
            }

            // 2. Normal re-encode
            yield return new Attempt("Encoding", Array.Empty<string>(), video.Concat(audio).ToArray());

            // 3. Last resort for damaged files / bad timestamps
            yield return new Attempt("Repair encoding",
                new[] { "-fflags", "+genpts+discardcorrupt", "-err_detect", "ignore_err" },
                video.Concat(audio).ToArray());
        }

        private async Task<(int ExitCode, string? Error)> RunFfmpegAsync(Attempt attempt, string inputPath, string tempPath, string outputPath,
            double duration, IProgress<ConversionProgress>? progress, CancellationToken ct)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error", "-nostats", "-progress", "pipe:1" };
            args.AddRange(attempt.InputArgs);
            args.AddRange(new[] { "-i", inputPath, "-map", "0:V:0", "-map", "0:a?", "-sn", "-dn" });
            args.AddRange(attempt.CodecArgs);
            args.AddRange(new[] { "-max_muxing_queue_size", "4096", "-movflags", "+faststart", "-f", "mp4", tempPath });
            foreach (var arg in args) startInfo.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = startInfo };
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var errors = new Queue<string>();
            process.ErrorDataReceived += (sender, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                lock (errors)
                {
                    errors.Enqueue(e.Data);
                    if (errors.Count > 20) errors.Dequeue();
                }
            };

            var watch = Stopwatch.StartNew();
            Report(attempt.Name, 0, null);

            process.Start();
            process.StandardInput.Close();
            process.BeginErrorReadLine();
            stall.CancelAfter(StallTimeout);

            try
            {
                double seconds = 0;
                double lastSeconds = -1;
                double? speed = null;
                string? line;

                while ((line = await process.StandardOutput.ReadLineAsync(stall.Token)) != null)
                {
                    var parts = line.Split('=', 2);
                    if (parts.Length != 2) continue;
                    string value = parts[1].Trim();

                    if (parts[0] == "out_time_us" && long.TryParse(value, out long us))
                    {
                        seconds = Math.Max(0, us / 1_000_000.0);
                    }
                    else if (parts[0] == "speed" && double.TryParse(value.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out double s))
                    {
                        speed = s;
                    }
                    else if (parts[0] == "progress")
                    {
                        if (seconds > lastSeconds)
                        {
                            lastSeconds = seconds;
                            stall.CancelAfter(StallTimeout);
                        }
                        Report(attempt.Name, seconds, speed);
                    }
                }

                await process.WaitForExitAsync(stall.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { }
                await process.WaitForExitAsync(CancellationToken.None);

                if (ct.IsCancellationRequested) throw;
                return (-1, $"ffmpeg stalled (no progress for {StallTimeout.TotalMinutes} minutes)");
            }

            process.WaitForExit(); // flushes the remaining stderr events

            lock (errors)
            {
                return (process.ExitCode, process.ExitCode == 0 ? null : string.Join("\n", errors.TakeLast(5)));
            }

            void Report(string status, double seconds, double? speed)
            {
                var current = new ConversionProgress
                {
                    Status = status,
                    // 100% is only reported once the output has been verified and saved
                    Percentage = duration > 0 ? (int)Math.Clamp(seconds / duration * 100, 0, 99) : 0,
                    ElapsedTime = watch.Elapsed,
                    EstimatedRemaining = speed > 0 && duration > seconds
                        ? TimeSpan.FromSeconds((duration - seconds) / speed.Value)
                        : TimeSpan.Zero
                };
                _progress[outputPath] = current;
                progress?.Report(current);
            }
        }

        private async Task<string?> VerifyAsync(string path, double sourceDuration, CancellationToken ct)
        {
            var result = await ProbeAsync(path, ct);
            if (result?.VideoCodec == null) return "Output has no readable video stream";

            if (sourceDuration > 0)
            {
                double tolerance = Math.Max(2.0, sourceDuration * 0.02);
                if (result.Duration < sourceDuration - tolerance)
                {
                    return $"Output is truncated ({result.Duration:F1}s of {sourceDuration:F1}s)";
                }
            }

            return null;
        }

        private async Task<MediaInfo?> ProbeAsync(string filePath, CancellationToken ct)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "ffprobe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };

            foreach (var arg in new[]
            {
                "-v", "quiet", "-show_entries", "stream=codec_type,codec_name,pix_fmt:stream_disposition=attached_pic:format=duration",
                "-of", "json", filePath
            }) startInfo.ArgumentList.Add(arg);

            using var process = Process.Start(startInfo)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));

            string output;
            try
            {
                output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return null;
            }

            if (process.ExitCode != 0) return null;

            using var doc = JsonDocument.Parse(output);
            double duration = 0;
            string? videoCodec = null, pixelFormat = null;
            var audio = new List<string>();

            if (doc.RootElement.TryGetProperty("format", out var format) && format.TryGetProperty("duration", out var d))
            {
                double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
            }

            if (doc.RootElement.TryGetProperty("streams", out var streams))
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    string? type = Text(stream, "codec_type");
                    bool isCoverArt = stream.TryGetProperty("disposition", out var disp)
                                      && disp.TryGetProperty("attached_pic", out var pic) && pic.GetInt32() == 1;

                    if (type == "video" && !isCoverArt && videoCodec == null)
                    {
                        videoCodec = Text(stream, "codec_name") ?? "unknown";
                        pixelFormat = Text(stream, "pix_fmt");
                    }
                    else if (type == "audio")
                    {
                        audio.Add(Text(stream, "codec_name") ?? "unknown");
                    }
                }
            }

            return new MediaInfo(duration, videoCodec, pixelFormat, audio);

            static string? Text(JsonElement element, string name)
                => element.TryGetProperty(name, out var value) ? value.GetString() : null;
        }

        private static ConversionResult Fail(string error) => new() { Success = false, Error = error };

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { }
        }
    }

    public class ConversionResult
    {
        public bool Success { get; set; }
        public string? OutputPath { get; set; }
        public TimeSpan Duration { get; set; }
        public string? Error { get; set; }
    }

    public class ConversionProgress
    {
        public int Percentage { get; set; }
        public TimeSpan ElapsedTime { get; set; }
        public TimeSpan EstimatedRemaining { get; set; }
        public string Status { get; set; } = string.Empty;
    }
}