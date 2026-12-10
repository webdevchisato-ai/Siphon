using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Siphon.Services
{
    public class UserConfig
    {
        public string Username { get; set; }
        public string PasswordHash { get; set; }
        public string Salt { get; set; }
        public int PendingPreservationMinutes { get; set; } = 2880;
        public int ApporvedRetentionMins { get; set; } = 60;
        public bool GenerateHeatmap { get; set; } = true;
        public string DefaultApprovedDirDisplayName { get; set; } = "Approved";
        public int cacheRetentionMinutes { get; set; } = 60;
        public bool PendingRetentionEnabled { get; set; } = true;
        public bool ApprovedRetentionEnabled { get; set; } = true;
        public double heatmapSensitivity { get; set; } = 2.7;
        public bool LookupPreviewGenerationEnabled { get; set; } = true;
        public string ExtensionApiKey { get; set; }
    }

    public class UserService
    {
        private readonly string _configPath;

        public UserService()
        {
            _configPath = Path.Combine(Directory.GetCurrentDirectory(), "Config", "userConfig.json");
        }

        public bool IsSetupRequired() => !File.Exists(_configPath);

        public int GetPreservationMinutes()
        {
            try
            {
                if (!File.Exists(_configPath)) return 2880;
                var config = JsonSerializer.Deserialize<UserConfig>(File.ReadAllText(_configPath));
                return config?.PendingPreservationMinutes ?? 2880;
            }
            catch { return 2880; }
        }

        public int GetApprovedRetentionMinutes()
        {
            try
            {
                if (!File.Exists(_configPath)) return 60;
                var config = JsonSerializer.Deserialize<UserConfig>(File.ReadAllText(_configPath));
                return config?.ApporvedRetentionMins ?? 60;
            }
            catch { return 60; }
        }

        public int GetCacheRetentionMinutes()
        {
            try
            {
                if (!File.Exists(_configPath)) return 60;
                var config = JsonSerializer.Deserialize<UserConfig>(File.ReadAllText(_configPath));
                return config?.cacheRetentionMinutes ?? 60;
            }
            catch { return 60; }
        }

        public UserConfig GetUserConfig()
        {
            if (!File.Exists(_configPath)) return null;
            try { return JsonSerializer.Deserialize<UserConfig>(File.ReadAllText(_configPath)); }
            catch { return null; }
        }

        public bool GetGenerateHeatmapStatus()
        {
            var config = GetUserConfig();
            if (config == null) return true; // Default to true if no config
            return config.GenerateHeatmap;

        }

        public string GetDefaultApprovedDirName()
        {
            var config = GetUserConfig();
            if (config == null) return "Approved"; // Default if no config
            if (string.IsNullOrEmpty(config.DefaultApprovedDirDisplayName)) return "Approved";
            return config.DefaultApprovedDirDisplayName;
        }

        public bool GetPendingRetentionEnabled()
        {
            var config = GetUserConfig();
            if (config == null) return true;
            return config.PendingRetentionEnabled;
        }

        public bool GetApprovedRetentionEnabled()
        {
            var config = GetUserConfig();
            if (config == null) return true;
            return config.ApprovedRetentionEnabled;
        }

        public double GetHeatmapSensitivity()
        {
            var config = GetUserConfig();
            if (config == null) return 2.7;
            return config.heatmapSensitivity;
        }

        public bool GetLookupPreviewGenerationStatus()
        {
            var config = GetUserConfig();
            if (config == null) return true;
            return config.LookupPreviewGenerationEnabled;
        }

        public void CreateUser(string username, string password, int preservationMinutes, int approvedPresservationMinutes, bool generateHeatmap, string defaultArrpovedDir)
        {
            // Initial creation
            var config = new UserConfig
            {
                Username = username,
                PendingPreservationMinutes = preservationMinutes,
                ApporvedRetentionMins = approvedPresservationMinutes,
                GenerateHeatmap = generateHeatmap,
                DefaultApprovedDirDisplayName = defaultArrpovedDir,
                cacheRetentionMinutes = 60,
                PendingRetentionEnabled = true,
                ApprovedRetentionEnabled = true,
                heatmapSensitivity = 2.7,
                LookupPreviewGenerationEnabled = true
            };
            SetPassword(config, password);
            SaveConfig(config);
        }

        public void UpdateConfiguration(string username, string newPassword, int preservationMinutes, int ApporvedRetentionMins, bool generateHeatmap, string defaultArrpovedDir, int cacheRetention, bool pendingRetentionOn, bool approvedRetentionOn, double heatmapSens, bool lookupPreviewGen)
        {
            // Load existing to preserve Salt/Hash if password isn't changing
            var config = GetUserConfig() ?? new UserConfig();

            config.Username = username;
            config.PendingPreservationMinutes = preservationMinutes;
            config.ApporvedRetentionMins = ApporvedRetentionMins;
            config.GenerateHeatmap = generateHeatmap;
            config.DefaultApprovedDirDisplayName = defaultArrpovedDir;
            config.cacheRetentionMinutes = cacheRetention;
            config.PendingRetentionEnabled = pendingRetentionOn;
            config.ApprovedRetentionEnabled = approvedRetentionOn;
            config.heatmapSensitivity = heatmapSens;
            config.LookupPreviewGenerationEnabled = lookupPreviewGen;

            if (!string.IsNullOrWhiteSpace(newPassword))
            {
                SetPassword(config, newPassword);
            }

            SaveConfig(config);
        }

        public bool ValidateUser(string username, string password)
        {
            if (!File.Exists(_configPath)) return false;
            try
            {
                var config = JsonSerializer.Deserialize<UserConfig>(File.ReadAllText(_configPath));
                if (config == null || !string.Equals(config.Username, username, StringComparison.OrdinalIgnoreCase))
                    return false;

                byte[] salt = Convert.FromBase64String(config.Salt);
                string hashedInput = HashPassword(password, salt);
                return hashedInput == config.PasswordHash;
            }
            catch { return false; }
        }

        private void SetPassword(UserConfig config, string password)
        {
            byte[] salt = new byte[128 / 8];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(salt);
            }
            config.Salt = Convert.ToBase64String(salt);
            config.PasswordHash = HashPassword(password, salt);
        }

        private string HashPassword(string password, byte[] salt)
        {
            return Convert.ToBase64String(KeyDerivation.Pbkdf2(
                password: password,
                salt: salt,
                prf: KeyDerivationPrf.HMACSHA256,
                iterationCount: 100000,
                numBytesRequested: 256 / 8));
        }

        private void SaveConfig(UserConfig config)
        {
            string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
            var dir = Path.GetDirectoryName(_configPath);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_configPath, json);
        }

        public string GetExtensionApiKey() => GetUserConfig()?.ExtensionApiKey ?? "";

        public string GenerateExtensionApiKey()
        {
            var config = GetUserConfig();
            if (config == null) return "";
            config.ExtensionApiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            SaveConfig(config);
            return config.ExtensionApiKey;
        }

        public bool ValidateExtensionApiKey(string key)
        {
            var stored = GetExtensionApiKey();
            if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(key)) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(stored), Encoding.UTF8.GetBytes(key));
        }
    }
}