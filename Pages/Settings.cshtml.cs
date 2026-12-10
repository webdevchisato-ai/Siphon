using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Siphon.Services;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Siphon.Pages
{
    public class SettingsModel : PageModel
    {
        private readonly IWebHostEnvironment _env;
        private readonly UserService _userService;
        private readonly DownloadManager _downloadManager;
        private readonly RetentionService _retentionService;
        private readonly ProviderService _providerService;
        // constructor: add parameter  ProviderService providerService
        // constructor body:           _providerService = providerService;
        private readonly string _dirsConfigPath;

        public SettingsModel(
            IWebHostEnvironment env,
            UserService userService,
            DownloadManager downloadManager,
            RetentionService retentionService,
            ProviderService providerService)
        {
            _env = env;
            _userService = userService;
            _downloadManager = downloadManager;
            _retentionService = retentionService;
            _providerService = providerService;
            _dirsConfigPath = Path.Combine(Directory.GetCurrentDirectory(), "Config", "extra_dirs.json");
        }

        [BindProperty] public string Username { get; set; }
        [BindProperty] public string Password { get; set; }
        [BindProperty] public int RetentionValue { get; set; }
        [BindProperty] public string RetentionUnit { get; set; }
        [BindProperty] public List<string> ExtraDirectories { get; set; } = new();
        [BindProperty] public int ApprovedRetentionValue { get; set; }
        [BindProperty] public string ApprovedRetentionUnit { get; set; }
        [BindProperty] public bool generateHeatmap { get; set; }
        [BindProperty] public string DefaultApprovedDirName { get; set; }
        [BindProperty] public int CacheRetentionValue { get; set; }
        [BindProperty] public string CacheRetentionUnit { get; set; }
        [BindProperty] public bool PendingRetentionEnabled { get; set; }
        [BindProperty] public bool ApprovedRetentionEnabled { get; set; }
        [BindProperty] public double HeatmapSensitivity { get; set; }
        [BindProperty] public bool LookupPreviewGeneration { get; set; }
        [BindProperty] public List<string> Providers { get; set; } = new();
        public string ExtensionApiKey { get; set; } = "";

        public void OnGet()
        {
            // 1. Load User Config
            var userConfig = _userService.GetUserConfig();
            if (userConfig != null)
            {
                Username = userConfig.Username;
                if (userConfig.PendingPreservationMinutes % 525600 == 0) { RetentionValue = userConfig.PendingPreservationMinutes / 525600; RetentionUnit = "Years"; }
                else if (userConfig.PendingPreservationMinutes % 43200 == 0) { RetentionValue = userConfig.PendingPreservationMinutes / 43200; RetentionUnit = "Months"; }
                else if (userConfig.PendingPreservationMinutes % 10080 == 0) { RetentionValue = userConfig.PendingPreservationMinutes / 10080; RetentionUnit = "Weeks"; }
                else if (userConfig.PendingPreservationMinutes % 1440 == 0) { RetentionValue = userConfig.PendingPreservationMinutes / 1440; RetentionUnit = "Days"; }
                else if (userConfig.PendingPreservationMinutes % 60 == 0) { RetentionValue = userConfig.PendingPreservationMinutes / 60; RetentionUnit = "Hours"; }
                else { RetentionValue = userConfig.PendingPreservationMinutes; RetentionUnit = "Minutes"; }

                if (userConfig.ApporvedRetentionMins % 525600 == 0) { ApprovedRetentionValue = userConfig.ApporvedRetentionMins / 525600; ApprovedRetentionUnit = "Years"; }
                else if (userConfig.ApporvedRetentionMins % 43200 == 0) { ApprovedRetentionValue = userConfig.ApporvedRetentionMins / 43200; ApprovedRetentionUnit = "Months"; }
                else if (userConfig.ApporvedRetentionMins % 10080 == 0) { ApprovedRetentionValue = userConfig.ApporvedRetentionMins / 10080; ApprovedRetentionUnit = "Weeks"; }
                else if (userConfig.ApporvedRetentionMins % 1440 == 0) { ApprovedRetentionValue = userConfig.ApporvedRetentionMins / 1440; ApprovedRetentionUnit = "Days"; }
                else if (userConfig.ApporvedRetentionMins % 60 == 0) { ApprovedRetentionValue = userConfig.ApporvedRetentionMins / 60; ApprovedRetentionUnit = "Hours"; }
                else { ApprovedRetentionValue = userConfig.ApporvedRetentionMins; ApprovedRetentionUnit = "Minutes"; }

                if (userConfig.cacheRetentionMinutes % 525600 == 0) { CacheRetentionValue = userConfig.cacheRetentionMinutes / 525600; CacheRetentionUnit = "Years"; }
                else if (userConfig.cacheRetentionMinutes % 43200 == 0) { CacheRetentionValue = userConfig.cacheRetentionMinutes / 43200; CacheRetentionUnit = "Months"; }
                else if (userConfig.cacheRetentionMinutes % 10080 == 0) { CacheRetentionValue = userConfig.cacheRetentionMinutes / 10080; CacheRetentionUnit = "Weeks"; }
                else if (userConfig.cacheRetentionMinutes % 1440 == 0) { CacheRetentionValue = userConfig.cacheRetentionMinutes / 1440; CacheRetentionUnit = "Days"; }
                else if (userConfig.cacheRetentionMinutes % 60 == 0) { CacheRetentionValue = userConfig.cacheRetentionMinutes / 60; CacheRetentionUnit = "Hours"; }
                else { CacheRetentionValue = userConfig.cacheRetentionMinutes; CacheRetentionUnit = "Minutes"; }

                generateHeatmap = userConfig.GenerateHeatmap;
                PendingRetentionEnabled = userConfig.PendingRetentionEnabled;
                ApprovedRetentionEnabled = userConfig.ApprovedRetentionEnabled;
                DefaultApprovedDirName = userConfig.DefaultApprovedDirDisplayName;
                HeatmapSensitivity = userConfig.heatmapSensitivity;
                LookupPreviewGeneration = userConfig.LookupPreviewGenerationEnabled;
                Providers = _providerService.GetProviders();
                ExtensionApiKey = _userService.GetExtensionApiKey();
            }

            // 2. Load Existing Directories
            if (System.IO.File.Exists(_dirsConfigPath))
            {
                try
                {
                    var json = System.IO.File.ReadAllText(_dirsConfigPath);
                    ExtraDirectories = JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
                }
                catch { }
            }
        }

        public IActionResult OnPost()
        {
            // 1. Calculate Minutes
            int minutes = RetentionValue;
            switch (RetentionUnit)
            {
                case "Hours": minutes *= 60; break;
                case "Days": minutes *= 1440; break;
                case "Weeks": minutes *= 10080; break;
                case "Months": minutes *= 43200; break;
                case "Years": minutes *= 525600; break;
            }

            int approvedMinutes = ApprovedRetentionValue;
            switch (ApprovedRetentionUnit)
            {
                case "Hours": approvedMinutes *= 60; break;
                case "Days": approvedMinutes *= 1440; break;
                case "Weeks": approvedMinutes *= 10080; break;
                case "Months": approvedMinutes *= 43200; break;
                case "Years": approvedMinutes *= 525600; break;
            }

            int cacheMinutes = CacheRetentionValue;
            switch (CacheRetentionUnit)
            {
                case "Hours": cacheMinutes *= 60; break;
                case "Days": cacheMinutes *= 1440; break;
                case "Weeks": cacheMinutes *= 10080; break;
                case "Months": cacheMinutes *= 43200; break;
                case "Years": cacheMinutes *= 525600; break;
            }

            // 2. Update User Config
            _userService.UpdateConfiguration(
                Username, 
                Password, 
                minutes, 
                approvedMinutes, 
                generateHeatmap, 
                DefaultApprovedDirName, 
                cacheMinutes, 
                PendingRetentionEnabled, 
                ApprovedRetentionEnabled, 
                HeatmapSensitivity,
                LookupPreviewGeneration
            );

            // 3. Handle Directory Logic (Create New & Delete Removed)

            // A. Sanitize Input List
            var newDirs = ExtraDirectories
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => SanitizeDirName(d))
                .Distinct()
                .ToList();

            // B. Load Old List (to find what was removed)
            var oldDirs = new List<string>();
            if (System.IO.File.Exists(_dirsConfigPath))
            {
                try
                {
                    oldDirs = JsonSerializer.Deserialize<List<string>>(System.IO.File.ReadAllText(_dirsConfigPath)) ?? new List<string>();
                }
                catch { }
            }

            // C. Save New Config
            var configDir = Path.GetDirectoryName(_dirsConfigPath);
            if (!Directory.Exists(configDir)) Directory.CreateDirectory(configDir);
            System.IO.File.WriteAllText(_dirsConfigPath, JsonSerializer.Serialize(newDirs));

            // D. Create New Directories
            foreach (var dir in newDirs)
            {
                var path = Path.Combine(_env.WebRootPath, "Extra_Approved", dir);
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            }

            // E. Delete Removed Directories
            // Identify directories present in OldDirs but NOT in NewDirs
            var removedDirs = oldDirs.Except(newDirs).ToList();
            foreach (var dir in removedDirs)
            {
                var path = Path.Combine(_env.WebRootPath, "Extra_Approved", dir);
                if (Directory.Exists(path))
                {
                    try
                    {
                        // 'true' means recursive delete. Be careful: this deletes all files inside!
                        Directory.Delete(path, true);
                    }
                    catch { /* Handle permission errors or locked files */ }
                }
            }

            _providerService.SetProviders(Providers ?? new List<string>());

            // 4. Broadcast Updates
            _retentionService.UpdateTimerInterval();
            _downloadManager.ReloadConfig();

            TempData["Message"] = "Settings saved. Directories updated.";
            return RedirectToPage();
        }

        private string SanitizeDirName(string name)
        {
            // Remove invalid chars to prevent "Path not found" errors
            string invalidChars = Regex.Escape(new string(Path.GetInvalidFileNameChars()));
            string invalidRe = string.Format(@"[{0}]+", invalidChars);
            return Regex.Replace(name, invalidRe, "_").Trim();
        }

        public IActionResult OnPostRegenerateKey()
        {
            _userService.GenerateExtensionApiKey();
            TempData["Message"] = "New extension API key generated. Update it in the browser extension.";
            return RedirectToPage();
        }
    }
}