using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Siphon.Models;
using Siphon.Services;

namespace Siphon.Pages
{
    public class ArchiveModel : PageModel
    {
        private readonly ArchiverService _archiverService;

        public ArchiveModel(ArchiverService archiverService)
        {
            _archiverService = archiverService;
        }

        public List<ArchiveItem> Files { get; set; } = new List<ArchiveItem>();

        [TempData]
        public string? Message { get; set; }

        // Pagination Properties
        [BindProperty(SupportsGet = true)]
        public int P { get; set; } = 1;
        public int TotalPages { get; set; }
        public int TotalRecords { get; set; }
        public int UnarchivedCount { get; set; }
        public const int PageSize = 100;

        public void OnGet()
        {
            // Safety check for invalid page numbers
            if (P < 1) P = 1;

            TotalRecords = _archiverService.GetTotalArchiveCount();
            TotalPages = (int)Math.Ceiling(TotalRecords / (double)PageSize);
            UnarchivedCount = _archiverService.GetUnarchivedCount();

            // If the last page was emptied by deletes, step back to the new last page
            if (TotalPages > 0 && P > TotalPages) P = TotalPages;

            // Fetch only the 100 records for the current page
            var archivedDownloads = _archiverService.GetPaginatedArchiveContents(P, PageSize);

            Files = archivedDownloads.Select(d => new ArchiveItem
            {
                Name = string.IsNullOrWhiteSpace(d.FileName) ? $"Archived_File_{d.Id}" : d.FileName,
                DownloadDateTime = d.DownloadDate ?? d.ArchiveDate,
                FileSize = d.FileSize,
                URL = d.URL,
                IsArchived = d.IsArchived
            }).ToList();
        }

        public IActionResult OnPostDelete(string url, int p)
        {
            if (!string.IsNullOrWhiteSpace(url))
            {
                _archiverService.RemoveDownloadArchive(url);
            }

            // Redirect back to the same page number we were just on
            return RedirectToPage(new { p = p });
        }

        public IActionResult OnPostToggleArchiveStatus(string url, int p)
        {
            if (!string.IsNullOrWhiteSpace(url))
            {
                _archiverService.ToggleArchivedStatus(url);
            }

            return RedirectToPage(new { p = p });
        }

        // Bulk: set the selected records to Archived (archived = true) or Downloaded (archived = false)
        public IActionResult OnPostSetStatusSelected(List<string> urls, bool archived, int p)
        {
            urls = CleanUrls(urls);
            if (urls.Count == 0)
            {
                Message = "Nothing selected.";
                return RedirectToPage(new { p });
            }

            int changed = _archiverService.SetArchivedStatus(urls, archived);
            Message = $"Marked {changed} record(s) as {(archived ? "Archived" : "Downloaded")}.";
            return RedirectToPage(new { p });
        }

        // Bulk: delete the selected records
        public IActionResult OnPostDeleteSelected(List<string> urls, int p)
        {
            urls = CleanUrls(urls);
            if (urls.Count == 0)
            {
                Message = "Nothing selected.";
                return RedirectToPage(new { p });
            }

            int removed = _archiverService.RemoveDownloads(urls);
            Message = $"Deleted {removed} record(s) from the archive.";
            return RedirectToPage(new { p });
        }

        // Every "Downloaded" record in the database becomes "Archived"
        public IActionResult OnPostArchiveAll(int p)
        {
            int changed = _archiverService.ArchiveAll();
            Message = changed == 0 ? "Nothing to archive." : $"Archived {changed} record(s).";
            return RedirectToPage(new { p });
        }

        public IActionResult OnPostAddRecord(string newUrl, string newFileName, string newStatus, DateTime? newDate)
        {
            newUrl = (newUrl ?? "").Trim();

            if (!Uri.TryCreate(newUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                Message = "Enter a valid http(s) URL.";
                return RedirectToPage(new { p = 1 });
            }

            string name = string.IsNullOrWhiteSpace(newFileName) ? GuessFileName(uri) : newFileName.Trim();
            bool added = _archiverService.AddRecord(newUrl, name, newStatus == "archived", newDate, null);

            Message = added ? $"Added \"{name}\" to the archive." : "That URL is already in the archive.";

            // New records sort to the top, so go to page 1 to show it
            return RedirectToPage(new { p = 1 });
        }

        private static List<string> CleanUrls(List<string>? urls) =>
            (urls ?? new List<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().ToList();

        private static string GuessFileName(Uri uri)
        {
            var last = uri.Segments.Select(s => s.Trim('/')).LastOrDefault(s => s.Length > 0);
            return string.IsNullOrWhiteSpace(last) ? uri.Host : System.Net.WebUtility.UrlDecode(last);
        }

        public string FormatBytes(long? bytes)
        {
            if (!bytes.HasValue) return "Unknown Size";

            string[] suffixes = { "B", "KB", "MB", "GB", "TB", "PB", "EB" };
            if (bytes.Value == 0) return "0 B";

            long bytesValue = Math.Abs(bytes.Value);
            int place = Convert.ToInt32(Math.Floor(Math.Log(bytesValue, 1024)));
            double num = Math.Round(bytesValue / Math.Pow(1024, place), 1);


            return (Math.Sign(bytes.Value) * num).ToString() + " " + suffixes[place];
        }
    }

    public class ArchiveItem
    {
        public string Name { get; set; } = string.Empty;
        public DateTime DownloadDateTime { get; set; }
        public long? FileSize { get; set; }
        public string URL { get; set; } = string.Empty;
        public bool IsArchived { get; set; }
    }
}