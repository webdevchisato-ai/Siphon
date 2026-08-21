using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Siphon.Services.LegacyDownloaders.Video
{
    /// <summary>
    /// Standalone cover/thumbnail lookup for missav URLs via the javinfo CLI.
    /// Self-contained: verifies the CLI is installed, installs it if not, then resolves
    /// the poster URL. Has no dependency on DownloadJob or the download pipeline.
    ///
    /// Deliberately does NOT use a headless browser. missav sits behind a Cloudflare
    /// check, so a Puppeteer navigation lands on a challenge page and finds no
    /// .plyr__poster element. The CLI's API returns the same URL that div's
    /// background-image points at (fourhoi.com/&lt;code&gt;/cover-n.jpg).
    /// </summary>
    public class MissavThumbnailResolver
    {
        private readonly string _javinfoApiKey;
        private readonly string _cliDirectory;
        private readonly ILogger _logger;

        // The install writes into a shared directory, and this resolver can run alongside
        // MissavDownloader. Serialise installs process-wide so two callers can't unpack
        // over each other.
        private static readonly SemaphoreSlim InstallLock = new SemaphoreSlim(1, 1);

        private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(90);

        // Recognised image extensions when scanning a response for a cover URL.
        private static readonly string[] ImageExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".avif" };

        // Matches CSI sequences (colour codes) and single-char escapes emitted by the
        // CLI's tracing logger. Left unstripped, the leading 0x1B breaks JsonDocument.
        private static readonly Regex AnsiEscapeRegex = new Regex(
            @"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])",
            RegexOptions.Compiled);

        public MissavThumbnailResolver(string jviAPIKey, ILogger logger, IWebHostEnvironment env)
        {
            _javinfoApiKey = jviAPIKey;
            _logger = logger;
            _cliDirectory = Path.Combine(env.ContentRootPath, "Binaries");
        }

        /// <summary>
        /// Overload for callers without an IWebHostEnvironment — pass the Binaries
        /// directory directly so both entry points share one CLI install.
        /// </summary>
        public MissavThumbnailResolver(string jviAPIKey, ILogger logger, string binariesDirectory)
        {
            _javinfoApiKey = jviAPIKey;
            _logger = logger;
            _cliDirectory = binariesDirectory;
        }

        /// <summary>
        /// Resolves the cover image URL for a missav video page.
        /// Returns null on any failure rather than throwing, so a missing thumbnail
        /// never fails the caller. Cancellation still propagates.
        /// </summary>
        public async Task<string> TryGetMissavThumbnail(string videoUrl, CancellationToken token = default)
        {
            _logger.LogInformation("[Missav-Thumb] Missav URL identified, attempting to find preview image");

            try
            {
                await EnsureCliInstalledAsync(token);

                string dvdCode = ExtractDvdCode(videoUrl);
                if (string.IsNullOrEmpty(dvdCode))
                {
                    _logger.LogWarning($"[Missav-Thumb] Could not extract a JAV code from: {videoUrl}");
                    return null;
                }

                _logger.LogInformation($"[Missav-Thumb] Extracted DVD Code: {dvdCode}");

                string rawOutput = await ExecuteCliAsync($"movie \"{dvdCode}\" --providers missav --json", token);
                string jsonOutput = ExtractJsonPayload(rawOutput);

                if (string.IsNullOrEmpty(jsonOutput))
                {
                    _logger.LogWarning($"[Missav-Thumb] No JSON payload in response for {dvdCode}.");
                    return null;
                }

                using var doc = JsonDocument.Parse(jsonOutput);

                // The cover lives under result; fall back to the whole document if the
                // response shape changes.
                JsonElement searchRoot = doc.RootElement;
                if (doc.RootElement.TryGetProperty("result", out var result))
                {
                    searchRoot = result;
                }

                string thumbnailUrl = ExtractPosterUrl(searchRoot);

                if (string.IsNullOrEmpty(thumbnailUrl))
                {
                    _logger.LogWarning($"[Missav-Thumb] No cover image found for {dvdCode}.");
                    return null;
                }

                _logger.LogInformation($"[Missav-Thumb] Extracted thumbnail URL: {thumbnailUrl}");
                return thumbnailUrl;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, $"[Missav-Thumb] Thumbnail lookup failed: {ex.Message}");
                return null;
            }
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

            // The installer may nest the binary (e.g. Binaries/javinfo/javinfo), so search
            // recursively for any file named "javinfo".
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

        private async Task EnsureCliInstalledAsync(CancellationToken token)
        {
            string execPath = ResolveExecutablePath(_cliDirectory);

            if (File.Exists(execPath) && !Directory.Exists(execPath))
            {
                _logger.LogInformation($"[Missav-Thumb] CLI is already installed at: {execPath}");
                return;
            }

            await InstallLock.WaitAsync(token);

            try
            {
                // Another caller may have installed it while we waited on the lock.
                execPath = ResolveExecutablePath(_cliDirectory);
                if (File.Exists(execPath) && !Directory.Exists(execPath))
                {
                    _logger.LogInformation($"[Missav-Thumb] CLI installed by another caller at: {execPath}");
                    return;
                }

                _logger.LogInformation("[Missav-Thumb] CLI not found. Running official installation script...");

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
                    _logger.LogWarning(ex, "[Missav-Thumb] Could not execute chmod +x on binaries directory.");
                }

                // Re-resolve and verify path post-install
                execPath = ResolveExecutablePath(_cliDirectory);
                if (!File.Exists(execPath) || Directory.Exists(execPath))
                {
                    throw new FileNotFoundException($"Installation script completed, but executable was not found in: {_cliDirectory}");
                }

                _logger.LogInformation($"[Missav-Thumb] CLI installed successfully at: {execPath}");
            }
            finally
            {
                InstallLock.Release();
            }
        }

        private async Task<string> ExecuteCliAsync(string arguments, CancellationToken token)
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

            if (!string.IsNullOrWhiteSpace(_javinfoApiKey))
            {
                psi.EnvironmentVariables["JAVINFO_API_KEY"] = _javinfoApiKey;
            }
            else
            {
                _logger.LogWarning("[Missav-Thumb] No API key supplied; the CLI will likely reject the request.");
            }

            _logger.LogInformation($"[Missav-Thumb] Executing: {execPath} {arguments}");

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

            _logger.LogWarning("[Missav-Thumb] CLI produced no stdout; falling back to stderr for the payload.");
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
                _logger.LogWarning(ex, "[Missav-Thumb] Failed to kill the javinfo CLI process.");
            }
        }

        private string ExtractDvdCode(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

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

        // Poster resolution. 'movie' exposes jacketFullUrl — the fourhoi cover-n.jpg that
        // the page's .plyr__poster div uses as its background-image.
        private string ExtractPosterUrl(JsonElement root)
        {
            string[] candidateKeys =
            {
                "jacketFullUrl",
                "jacket_full_url",
                "jacketThumbUrl",
                "jacket_thumb_url",
                "poster",
                "cover",
                "coverUrl",
                "image"
            };

            foreach (string key in candidateKeys)
            {
                if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    string val = value.GetString();
                    if (IsImageUrl(val))
                    {
                        return val;
                    }
                }
            }

            return FindImageLink(root);
        }

        private static bool IsImageUrl(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            if (!value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Ignore any query string when testing the extension.
            int queryIndex = value.IndexOf('?');
            string pathPart = queryIndex >= 0 ? value.Substring(0, queryIndex) : value;

            return ImageExtensions.Any(ext => pathPart.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        }

        private string FindImageLink(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                string val = element.GetString();
                if (IsImageUrl(val))
                {
                    return val;
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in element.EnumerateObject())
                {
                    string res = FindImageLink(prop.Value);
                    if (res != null) return res;
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    string res = FindImageLink(item);
                    if (res != null) return res;
                }
            }

            return null;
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

            // Log lines can legitimately contain '{' (tracing span fields), so test each
            // candidate start position until one yields a balanced object that parses.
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
    }
}