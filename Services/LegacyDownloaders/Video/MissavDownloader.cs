using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

// dropped because it required a complex save and download from saved with an account, will be easier for the user to nav and do it manually. esspecially as it is quite niche

namespace Siphon.Services.LegacyDownloaders.Video
{
    public class MissavDownloader
    {
        // --- CLI Configuration ---
        // Requires an API key from app.javinfo.dev. 
        // Best practice is to move this to your appsettings.json or environment variables.
        private readonly string _javinfoApiKey;

        // Define where the CLI should be installed.
        private readonly string _cliDirectory;

        private readonly string _path;
        private readonly string _url;
        private readonly DownloadJob _job;
        private readonly Dictionary<string, string> _cookies;
        private readonly ILogger _logger;
        private readonly IWebHostEnvironment _env;

        // How long to wait on the CLI before giving up.
        private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(90);

        // Port and max variant height for the CLI's local HLS re-stream daemon.
        // Passed as env vars (PORT / MAX_HEIGHT) rather than flags, per the CLI docs.
        private const string ServePort = "8787";
        private const string ServeMaxHeight = "1080";

        // How many trailing stderr lines to keep for diagnostics when ffmpeg fails.
        private const int FfmpegErrorTailLines = 25;

        // Minimum gap between throughput samples. ffmpeg emits progress roughly twice a
        // second, which is too jittery to display raw.
        private const double SpeedSampleIntervalSeconds = 1.0;

        // EMA weight for each new sample. Lower = smoother but slower to react.
        private const double SpeedSmoothingFactor = 0.3;

        // Matches CSI sequences (colour codes) and single-char escapes emitted by the CLI's tracing logger.
        private static readonly Regex AnsiEscapeRegex = new Regex(
            @"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])",
            RegexOptions.Compiled);

        public MissavDownloader(string path, string url, DownloadJob job, string jviAPIKey, ILogger logger, IWebHostEnvironment env)
        {
            _path = path;
            _url = url;
            _job = job;
            _javinfoApiKey = jviAPIKey;
            _logger = logger;
            _env = env;

            _cliDirectory = Path.Combine(_env.ContentRootPath, "Binaries");
        }

        private static string ResolveExecutablePath(string baseDir)
        {
            if (!Directory.Exists(baseDir))
            {
                return Path.Combine(baseDir, "javinfo");
            }

            // Direct path check: /app/Binaries/javinfo
            string directPath = Path.Combine(baseDir, "javinfo");
            if (File.Exists(directPath) && !Directory.Exists(directPath))
            {
                return directPath;
            }

            // Search recursively for any file named "javinfo" in the installation directory
            try
            {
                var files = Directory.GetFiles(baseDir, "javinfo", SearchOption.AllDirectories);
                var validFile = files.FirstOrDefault(f => File.Exists(f) && !Directory.Exists(f));
                if (!string.IsNullOrEmpty(validFile))
                {
                    return validFile;
                }
            }
            catch
            {
                // Fallback to direct path if directory traversal fails
            }

            return directPath;
        }

        public async Task Download(CancellationToken token)
        {
            _logger.LogInformation($"[Missav-javinfo] Starting CLI workflow for: {_url}");
            _job.Status = "Initializing CLI...";

            try
            {
                // 1. Ensure the CLI is installed
                await EnsureCliInstalledAsync(token);

                // 2. Extract DVD Code from URL (e.g., https://missav.ws/ebod-391 -> EBOD-391)
                string dvdCode = ExtractDvdCode(_url);
                if (string.IsNullOrEmpty(dvdCode))
                {
                    throw new Exception($"Could not extract a valid JAV code from the URL: {_url}");
                }

                _job.Status = $"Resolving streams for {dvdCode}...";
                _logger.LogInformation($"[Missav-javinfo] Extracted DVD Code: {dvdCode}");

                // 3. Open a session on the CLI's local HLS proxy.
                //    The proxy handles the Referer/UA injection and the .jpeg -> .ts segment
                //    rewrite that ffmpeg needs; hitting the CDN directly returns 403.
                string playUrl = await OpenProxySessionAsync(dvdCode, token);

                if (string.IsNullOrEmpty(playUrl))
                {
                    throw new Exception("Failed to obtain a playback URL from the javinfo serve daemon.");
                }

                _logger.LogInformation($"[Missav-javinfo] Proxy playback URL: {playUrl}");

                // 4. Set up the file paths
                string videoTitle = dvdCode.ToUpper();
                string safeName = SharedScraperLogic.SanitizeFileName(videoTitle, _path);
                string fullPath = Path.Combine(_path, $"{safeName}.mp4");
                _job.FinalFilePath = fullPath;
                _job.Filename = safeName;
                _job.Status = "Downloading stream...";

                // 5. Download and mux via ffmpeg
                await DownloadStreamWithFfmpegAsync(playUrl, fullPath, token);

                _job.Progress = 100;
                _job.Status = "Completed";
                _logger.LogInformation("[Missav-javinfo] Download completed successfully.");
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("[Missav-javinfo] Download was cancelled by user.");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"[Missav-javinfo] Error: {ex.Message}");
                _job.Status = "Failed";
                throw;
            }
        }

        private string ExtractDvdCode(string url)
        {
            // FC2 titles are FC2-PPV-<6-10 digits> and must be handled before the generic
            // pattern below. That pattern can't match "fc2" (a digit sits inside the letter
            // run), so it skips to "ppv-" and greedily takes only the first five digits,
            // turning fc2-ppv-4955925 into the non-existent code PPV-49559.
            var fc2Match = Regex.Match(url, @"fc2[-_]?(?:ppv[-_]?)?(\d{6,10})", RegexOptions.IgnoreCase);
            if (fc2Match.Success)
            {
                return $"FC2-PPV-{fc2Match.Groups[1].Value}";
            }

            // Matches standard JAV formats like EBOD-391, SSIS-001, YST-356, etc.
            // The (?!\d) guard stops a longer numeric run being silently truncated to a
            // wrong-but-plausible code; a non-match surfaces as a clear error instead.
            var match = Regex.Match(url, @"([a-zA-Z]{2,5}-\d{3,5})(?!\d)", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value.ToUpper() : null;
        }

        private async Task EnsureCliInstalledAsync(CancellationToken token)
        {
            string execPath = ResolveExecutablePath(_cliDirectory);

            if (File.Exists(execPath) && !Directory.Exists(execPath))
            {
                _logger.LogInformation($"[Missav-javinfo] CLI is already installed at: {execPath}");
                return;
            }

            _logger.LogInformation("[Missav-javinfo] CLI not found. Running official installation script...");
            _job.Status = "Installing javinfo CLI...";

            if (!Directory.Exists(_cliDirectory))
            {
                Directory.CreateDirectory(_cliDirectory);
            }

            var psi = new ProcessStartInfo
            {
                FileName = "bash",
                Arguments = "-c \"curl -fsSL https://javinfo.dev/install.sh | bash\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // Force the installer to use our specific directory rather than ~/.local/bin
            psi.EnvironmentVariables["INSTALL_DIR"] = _cliDirectory;

            using var process = new Process { StartInfo = psi };
            process.Start();

            await process.WaitForExitAsync(token);

            if (process.ExitCode != 0)
            {
                string error = await process.StandardError.ReadToEndAsync(token);
                throw new Exception($"Failed to install javinfo CLI. Exit: {process.ExitCode}. Error: {error}");
            }

            // Grant execution permissions recursively to ensure nested binaries are executable
            try
            {
                var chmodPsi = new ProcessStartInfo
                {
                    FileName = "chmod",
                    Arguments = $"-R +x \"{_cliDirectory}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var chmodProc = Process.Start(chmodPsi);
                await chmodProc.WaitForExitAsync(token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Missav-javinfo] Could not execute chmod +x on binaries directory.");
            }

            // Re-resolve and verify path post-install
            execPath = ResolveExecutablePath(_cliDirectory);
            if (!File.Exists(execPath) || Directory.Exists(execPath))
            {
                throw new FileNotFoundException($"Installation script completed, but executable was not found in: {_cliDirectory}");
            }

            _logger.LogInformation($"[Missav-javinfo] CLI installed successfully at: {execPath}");
        }

        // Builds the argument string for the metadata lookup.
        private string BuildCliArguments(string dvdCode)
        {
            return $"movie \"{dvdCode}\" --providers missav --json";
        }

        // Builds the argument string for the proxy session.
        // 'open' auto-starts the serve daemon unless --no-start is passed.
        // NOTE: --ttl <hours> can be added here to expire sessions; the docs show it under
        // 'javinfo serve open', so verify it's accepted on the top-level 'open' first.
        private string BuildOpenArguments(string dvdCode)
        {
            return $"open \"{dvdCode}\" --json";
        }

        private async Task<string> ExecuteJavInfoCliAsync(string arguments, CancellationToken token)
        {
            string execPath = ResolveExecutablePath(_cliDirectory);

            if (!File.Exists(execPath) || Directory.Exists(execPath))
            {
                throw new FileNotFoundException($"javinfo executable not found at: {execPath}");
            }

            var psi = new ProcessStartInfo
            {
                FileName = execPath,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = _cliDirectory
            };

            // The CLI's tracing logger colourises output by default, which injects ANSI
            // escape sequences (0x1B) into the stream and breaks JSON parsing.
            psi.EnvironmentVariables["NO_COLOR"] = "1";
            psi.EnvironmentVariables["CLICOLOR"] = "0";
            psi.EnvironmentVariables["TERM"] = "dumb";

            // Serve daemon configuration (documented env equivalents of --port / --max-height).
            psi.EnvironmentVariables["PORT"] = ServePort;
            psi.EnvironmentVariables["MAX_HEIGHT"] = ServeMaxHeight;

            if (!string.IsNullOrWhiteSpace(_javinfoApiKey))
            {
                psi.EnvironmentVariables["JAVINFO_API_KEY"] = _javinfoApiKey;
            }
            else
            {
                _logger.LogWarning("[Missav-javinfo] No API key supplied; the CLI will likely reject the request.");
            }

            _logger.LogInformation($"[Missav-javinfo] Executing: {execPath} {arguments}");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(CliTimeout);

            using var process = new Process { StartInfo = psi };
            process.Start();

            // Read both streams concurrently to avoid deadlocking on a full pipe buffer.
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                TryKill(process);
                throw new TimeoutException($"javinfo CLI did not complete within {CliTimeout.TotalSeconds:0} seconds.");
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            if (process.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                throw new Exception($"javinfo CLI exited with code {process.ExitCode}. Output:\n{Truncate(StripAnsi(detail), 2000)}");
            }

            // Normal case: JSON on stdout, tracing logs on stderr.
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                return stdout;
            }

            // Some builds write everything to stderr — fall back to it rather than failing
            // with a misleading "empty output" error.
            _logger.LogWarning("[Missav-javinfo] CLI produced no stdout; falling back to stderr for the payload.");
            return stderr;
        }

        private void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Missav-javinfo] Failed to kill the javinfo CLI process.");
            }
        }

        private async Task<string> OpenProxySessionAsync(string dvdCode, CancellationToken token)
        {
            _job.Status = "Starting local stream proxy...";

            string rawOutput = await ExecuteJavInfoCliAsync(BuildOpenArguments(dvdCode), token);

            if (string.IsNullOrWhiteSpace(rawOutput))
            {
                throw new Exception("javinfo open returned empty output.");
            }

            string jsonOutput = ExtractJsonPayload(rawOutput);

            if (string.IsNullOrEmpty(jsonOutput))
            {
                throw new Exception($"Failed to locate valid JSON block in javinfo open output. Raw output:\n{Truncate(StripAnsi(rawOutput), 2000)}");
            }

            try
            {
                using var doc = JsonDocument.Parse(jsonOutput);
                string playUrl = ExtractPlayUrl(doc.RootElement);

                if (string.IsNullOrEmpty(playUrl))
                {
                    throw new Exception($"No playback URL found in javinfo open response. Sanitized output:\n{Truncate(jsonOutput, 2000)}");
                }

                // The daemon reports a LAN address, which may be a bridge IP that isn't
                // routable from inside this container. It binds 0.0.0.0, so rewrite to loopback.
                return RewriteToLoopback(playUrl);
            }
            catch (JsonException ex)
            {
                throw new Exception($"Failed to parse JSON response from javinfo open: {ex.Message}. Sanitized output:\n{Truncate(jsonOutput, 2000)}", ex);
            }
        }

        // The JSON shape of 'open --json' isn't documented, so check the likely key names
        // before falling back to a scan for any proxy-looking .m3u8 URL.
        private string ExtractPlayUrl(JsonElement root)
        {
            string[] candidateKeys = { "play", "playUrl", "play_url", "url", "m3u8" };

            foreach (string key in candidateKeys)
            {
                if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    string val = value.GetString();
                    if (!string.IsNullOrEmpty(val) && val.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        return val;
                    }
                }
            }

            _logger.LogWarning("[Missav-javinfo] No known play-URL key present; scanning response for an m3u8 link.");
            return FindM3u8Link(root);
        }

        private string RewriteToLoopback(string playUrl)
        {
            try
            {
                var uri = new Uri(playUrl);

                if (uri.IsLoopback)
                {
                    return playUrl;
                }

                var builder = new UriBuilder(uri) { Host = "127.0.0.1" };
                string rewritten = builder.Uri.ToString();

                _logger.LogInformation($"[Missav-javinfo] Rewrote proxy host {uri.Host} -> 127.0.0.1");
                return rewritten;
            }
            catch (UriFormatException)
            {
                _logger.LogWarning($"[Missav-javinfo] Could not parse proxy URL, using as-is: {playUrl}");
                return playUrl;
            }
        }

        // Retained as a diagnostic / fallback path. The CDN rejects direct requests with 403,
        // so this is only useful for inspecting metadata or if surrit ever stops blocking.
        private async Task<string?> GetStreamUrlFromCliAsync(string dvdCode, CancellationToken token)
        {
            string rawOutput = await ExecuteJavInfoCliAsync(BuildCliArguments(dvdCode), token);

            if (string.IsNullOrWhiteSpace(rawOutput))
            {
                throw new Exception("javinfo CLI returned empty output.");
            }

            // The CLI can interleave ANSI-coloured tracing logs with the JSON payload, so strip
            // escape sequences first, then pull out the first balanced object that actually parses.
            string jsonOutput = ExtractJsonPayload(rawOutput);

            if (string.IsNullOrEmpty(jsonOutput))
            {
                throw new Exception($"Failed to locate valid JSON block in javinfo output. Raw output:\n{Truncate(StripAnsi(rawOutput), 2000)}");
            }

            try
            {
                using var doc = JsonDocument.Parse(jsonOutput);
                var root = doc.RootElement;

                if (root.TryGetProperty("result", out var result) &&
                    result.TryGetProperty("extra", out var extra) &&
                    extra.TryGetProperty("streams", out var streams) &&
                    streams.TryGetProperty("master", out var masterStream) &&
                    masterStream.ValueKind == JsonValueKind.String)
                {
                    return masterStream.GetString();
                }

                // Shape changed or master was null: fall back to a recursive scan for any .m3u8 link.
                string fallback = FindM3u8Link(root);
                if (!string.IsNullOrEmpty(fallback))
                {
                    _logger.LogWarning("[Missav-javinfo] 'result.extra.streams.master' missing; used recursive m3u8 fallback.");
                    return fallback;
                }

                return null;
            }
            catch (JsonException ex)
            {
                throw new Exception($"Failed to parse JSON response from javinfo: {ex.Message}. Sanitized Output:\n{Truncate(jsonOutput, 2000)}", ex);
            }
        }

        private static string StripAnsi(string value)
        {
            return string.IsNullOrEmpty(value) ? value : AnsiEscapeRegex.Replace(value, string.Empty);
        }

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            {
                return value;
            }

            return value.Substring(0, maxLength) + $"... [truncated, {value.Length} chars total]";
        }

        private static string ExtractJsonPayload(string rawOutput)
        {
            if (string.IsNullOrWhiteSpace(rawOutput))
            {
                return null;
            }

            string clean = StripAnsi(rawOutput);

            // Log lines can legitimately contain '{' (tracing span fields), so test each candidate
            // start position until one yields a balanced object that JsonDocument accepts.
            for (int start = clean.IndexOf('{'); start != -1; start = clean.IndexOf('{', start + 1))
            {
                string candidate = ReadBalancedObject(clean, start);
                if (string.IsNullOrEmpty(candidate))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(candidate);
                    return candidate;
                }
                catch (JsonException)
                {
                    // Not the payload, keep scanning.
                }
            }

            return null;
        }

        private static string ReadBalancedObject(string text, int start)
        {
            int depth = 0;
            bool inString = false;
            bool escaped = false;

            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];

                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (c == '\\')
                    {
                        escaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }

                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                }
                else if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return text.Substring(start, (i - start) + 1);
                    }
                }
            }

            return null;
        }

        private string FindM3u8Link(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                string val = element.GetString();
                if (val != null && val.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    return val;
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                // Prefer 'master' stream if available, otherwise 'variant'
                if (element.TryGetProperty("master", out JsonElement masterProp) && masterProp.ValueKind == JsonValueKind.String)
                {
                    return masterProp.GetString();
                }

                foreach (var prop in element.EnumerateObject())
                {
                    string res = FindM3u8Link(prop.Value);
                    if (res != null) return res;
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    string res = FindM3u8Link(item);
                    if (res != null) return res;
                }
            }

            return null;
        }

        private string BuildFfmpegArguments(string playUrl, string outputPath)
        {
            // Source is the CLI's local proxy, so no site headers are needed here —
            // the daemon injects Referer/UA upstream and normalises the segment extensions.
            var args = new List<string>
            {
                "-y",
                "-hide_banner",
                "-reconnect 1",
                "-reconnect_streamed 1",
                "-reconnect_delay_max 5",
                "-protocol_whitelist file,http,https,tcp,tls,crypto",
                $"-i \"{playUrl}\"",
                "-c copy",
                "-bsf:a aac_adtstoasc",
                "-movflags +faststart",
                $"\"{outputPath}\""
            };

            return string.Join(" ", args);
        }

        // Converts a byte count reported by ffmpeg into plain bytes.
        // ffmpeg 6+ reports KiB/MiB; older builds report kB. Both are 1024-based.
        private static long ParseSizeToBytes(string value, string unit)
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount))
            {
                return -1;
            }

            double multiplier = unit.ToLowerInvariant() switch
            {
                "b" => 1d,
                "kb" or "kib" => 1024d,
                "mb" or "mib" => 1024d * 1024d,
                "gb" or "gib" => 1024d * 1024d * 1024d,
                _ => -1d
            };

            if (multiplier < 0)
            {
                return -1;
            }

            return (long)(amount * multiplier);
        }

        private static string FormatSpeed(double bytesPerSecond)
        {
            if (bytesPerSecond <= 0)
            {
                return "-- KB/s";
            }

            if (bytesPerSecond >= 1024d * 1024d)
            {
                return $"{bytesPerSecond / (1024d * 1024d):0.0} MB/s";
            }

            if (bytesPerSecond >= 1024d)
            {
                return $"{bytesPerSecond / 1024d:0.0} KB/s";
            }

            return $"{bytesPerSecond:0} B/s";
        }

        private async Task DownloadStreamWithFfmpegAsync(string playUrl, string outputPath, CancellationToken token)
        {
            // Pulls the HLS segments from the local javinfo proxy and muxes them into an MP4 container.
            string arguments = BuildFfmpegArguments(playUrl, outputPath);

            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = arguments,
                RedirectStandardError = true, // ffmpeg outputs progress to stderr
                UseShellExecute = false,
                CreateNoWindow = true
            };

            _logger.LogInformation($"[Missav-javinfo] Invoking ffmpeg for: {playUrl}");

            using var process = new Process { StartInfo = psi };
            process.Start();

            TimeSpan totalDuration = TimeSpan.Zero;
            var durationRegex = new Regex(@"Duration:\s+(?<time>\d{2}:\d{2}:\d{2}\.\d{2})");
            var timeRegex = new Regex(@"time=(?<time>\d{2}:\d{2}:\d{2}\.\d{2})");

            // Cumulative bytes written so far. The leading L appears on ffmpeg's final
            // summary line (Lsize=), which is matched here too so the last sample counts.
            var sizeRegex = new Regex(@"\bL?size=\s*(?<value>\d+(?:\.\d+)?)\s*(?<unit>[KMG]?i?B)\b", RegexOptions.IgnoreCase);

            // Throughput tracking: difference the cumulative byte count against wall clock.
            var clock = Stopwatch.StartNew();
            long lastBytes = -1;
            double lastSampleSeconds = 0;
            double smoothedBytesPerSecond = 0;

            // Keep a rolling tail of stderr so a failure reports the real cause rather than
            // a generic "check ffmpeg is installed" message.
            var errorTail = new Queue<string>();

            var reader = process.StandardError;
            string line;

            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (token.IsCancellationRequested)
                {
                    TryKill(process);
                    break;
                }

                if (string.IsNullOrEmpty(line)) continue;

                // Progress lines are noise; everything else is worth keeping for diagnostics.
                string trimmed = line.TrimStart();
                if (!trimmed.StartsWith("frame=") && !trimmed.StartsWith("size="))
                {
                    errorTail.Enqueue(line);
                    if (errorTail.Count > FfmpegErrorTailLines)
                    {
                        errorTail.Dequeue();
                    }
                }

                // Extract total duration
                if (totalDuration == TimeSpan.Zero)
                {
                    var durationMatch = durationRegex.Match(line);
                    if (durationMatch.Success && TimeSpan.TryParse(durationMatch.Groups["time"].Value, out TimeSpan parsedDuration))
                    {
                        totalDuration = parsedDuration;
                    }
                }

                // Extract current time and update progress
                var timeMatch = timeRegex.Match(line);
                if (timeMatch.Success && totalDuration.TotalSeconds > 0)
                {
                    if (TimeSpan.TryParse(timeMatch.Groups["time"].Value, out TimeSpan currentTime))
                    {
                        double progress = (currentTime.TotalSeconds / totalDuration.TotalSeconds) * 100;
                        _job.Progress = Math.Min(100, Math.Max(0, progress));
                    }
                }

                // Derive throughput from the change in cumulative bytes over elapsed time.
                var sizeMatch = sizeRegex.Match(line);
                if (!sizeMatch.Success)
                {
                    continue;
                }

                long currentBytes = ParseSizeToBytes(sizeMatch.Groups["value"].Value, sizeMatch.Groups["unit"].Value);
                if (currentBytes < 0)
                {
                    continue;
                }

                double nowSeconds = clock.Elapsed.TotalSeconds;

                if (lastBytes < 0)
                {
                    // First reading establishes the baseline; no interval to measure yet.
                    lastBytes = currentBytes;
                    lastSampleSeconds = nowSeconds;
                    continue;
                }

                double elapsed = nowSeconds - lastSampleSeconds;
                if (elapsed < SpeedSampleIntervalSeconds)
                {
                    continue;
                }

                long deltaBytes = currentBytes - lastBytes;
                lastBytes = currentBytes;
                lastSampleSeconds = nowSeconds;

                // A negative delta means ffmpeg restarted its counter; skip rather than
                // report a nonsense figure.
                if (deltaBytes < 0)
                {
                    continue;
                }

                double instantSpeed = deltaBytes / elapsed;

                smoothedBytesPerSecond = smoothedBytesPerSecond <= 0
                    ? instantSpeed
                    : (SpeedSmoothingFactor * instantSpeed) + ((1 - SpeedSmoothingFactor) * smoothedBytesPerSecond);

                // Surface the rate on the job. If DownloadJob gains a dedicated speed
                // property, set it here instead of folding the text into Status.
                _job.DownloadSpeed = FormatSpeed(smoothedBytesPerSecond);
                _job.Status = $"Downloading stream...";
            }

            await process.WaitForExitAsync(token);

            if (process.ExitCode != 0)
            {
                // Note: Exit code 255 is often returned by ffmpeg when a cancellation token kills the process, which is standard.
                if (!token.IsCancellationRequested)
                {
                    var message = new StringBuilder();
                    message.Append($"ffmpeg exited with code {process.ExitCode}.");

                    // ffmpeg truncates negative AVERROR values to a single byte on exit.
                    if (process.ExitCode == 8)
                    {
                        message.Append(" This maps to HTTP 403 Forbidden — the proxy session token may be invalid, or the daemon rejected the request.");
                    }

                    if (errorTail.Count > 0)
                    {
                        message.Append($"\nffmpeg output:\n{string.Join("\n", errorTail)}");
                    }

                    throw new Exception(message.ToString());
                }
            }
        }
    }
}