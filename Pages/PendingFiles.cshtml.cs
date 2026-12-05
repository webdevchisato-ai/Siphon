using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System.IO;
using System.Text.Json;
using Siphon.Services;

namespace Siphon.Pages
{
    public class PendingFilesModel : PageModel
    {
        private readonly string _pendingPath;
        private readonly IVideoConverterService _converter;

        public PendingFilesModel(IVideoConverterService converter)
        {
            _pendingPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "Pending");
            _converter = converter;
        }

        public void OnGet()
        {
            // Nothing to do here, the page will load files via AJAX
        }

        public IActionResult OnGetGetFiles()
        {
            try
            {
                if (!Directory.Exists(_pendingPath))
                {
                    return new JsonResult(new List<object>());
                }

                var files = Directory.GetFiles(_pendingPath)
                    .Select(file => new
                    {
                        path = file,
                        name = Path.GetFileName(file),
                        size = new FileInfo(file).Length,
                        modified = new FileInfo(file).LastWriteTime,
                        status = GetFileStatus(file),
                        isConverting = IsFileConverting(file),
                        conversionProgress = GetConversionProgress(file)
                    })
                    .ToList();

                return new JsonResult(files);
            }
            catch (Exception ex)
            {
                return new JsonResult(new { error = ex.Message });
            }
        }

        public IActionResult OnPostDelete([FromBody] DeleteRequest request)
        {
            try
            {
                if (System.IO.File.Exists(request.Path))
                {
                    System.IO.File.Delete(request.Path);
                    return new JsonResult(new { success = true });
                }
                else
                {
                    return new JsonResult(new { success = false, message = "File not found" });
                }
            }
            catch (Exception ex)
            {
                return new JsonResult(new { success = false, message = ex.Message });
            }
        }

        public async Task<IActionResult> OnPostConvert([FromBody] ConvertRequest request)
        {
            try
            {
                // Get the file info to determine what we're converting from
                var fileInfo = new FileInfo(request.Path);
                var fileName = fileInfo.Name;
                var extension = fileInfo.Extension.ToLower();

                // Create output path (convert to MP4)
                var outputPath = Path.Combine(_pendingPath, Path.ChangeExtension(fileName, ".mp4"));

                // Perform the conversion asynchronously
                var result = await _converter.ConvertVideoAsync(request.Path, outputPath);

                if (result.Success)
                {
                    return new JsonResult(new { success = true, outputPath = outputPath });
                }
                else
                {
                    return new JsonResult(new { success = false, message = result.Error ?? "Conversion failed" });
                }
            }
            catch (Exception ex)
            {
                return new JsonResult(new { success = false, message = ex.Message });
            }
        }

        public async Task<IActionResult> OnPostConvertAll()
        {
            try
            {
                var files = Directory.GetFiles(_pendingPath);
                var conversionTasks = new List<Task>();

                foreach (var file in files)
                {
                    var fileInfo = new FileInfo(file);
                    if (IsVideoFile(fileInfo.Extension)) // Only convert video files
                    {
                        var fileName = fileInfo.Name;
                        var outputPath = Path.Combine(_pendingPath, Path.ChangeExtension(fileName, ".mp4"));

                        var task = _converter.ConvertVideoAsync(file, outputPath);
                        conversionTasks.Add(task);
                    }
                }

                await Task.WhenAll(conversionTasks);

                return new JsonResult(new { success = true });
            }
            catch (Exception ex)
            {
                return new JsonResult(new { success = false, message = ex.Message });
            }
        }

        private string GetFileStatus(string filePath)
        {
            try
            {
                var extension = Path.GetExtension(filePath).ToLower();
                if (extension == ".mp4" || extension == ".mov" || extension == ".avi" || extension == ".mkv")
                {
                    return "Converted";
                }
                else if (extension == ".tmp")
                {
                    return "Downloading";
                }
                else
                {
                    return "Pending";
                }
            }
            catch
            {
                return "Unknown";
            }
        }

        private bool IsFileConverting(string filePath)
        {
            // This would be more sophisticated in a real implementation
            // For now, we'll just return false as the basic implementation doesn't track conversion state
            return false;
        }

        private int GetConversionProgress(string filePath)
        {
            // This would be more sophisticated in a real implementation
            // For now, we'll just return 0 as the basic implementation doesn't track progress
            return 0;
        }

        private bool IsVideoFile(string extension)
        {
            var videoExtensions = new[] { ".mp4", ".mov", ".avi", ".mkv", ".wmv", ".webm", ".flv" };
            return videoExtensions.Contains(extension.ToLower());
        }

        public class DeleteRequest
        {
            public string Path { get; set; }
        }

        public class ConvertRequest
        {
            public string Path { get; set; }
        }
    }
}