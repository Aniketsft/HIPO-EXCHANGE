using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AutoEmailer
{
    public class RptProfile
    {
        public string Id { get; set; } = "";
        public SmtpConfig SmtpConfig { get; set; } = new SmtpConfig();
        public string SubjectTemplate { get; set; } = "";
        public string HtmlTemplate { get; set; } = "";
        public string CC { get; set; } = "";
        public string BCC { get; set; } = "";
        public string StaticAttachmentPath { get; set; } = "";
        public bool EnableEncryption { get; set; }
    }

    public class ProfileManager
    {
        private readonly string _filePath;

        public ProfileManager(string? filePath = null)
        {
            _filePath = string.IsNullOrWhiteSpace(filePath)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "profiles.json")
                : filePath;
        }

        public string FilePath => _filePath;

        public List<RptProfile> LoadProfiles()
        {
            if (!File.Exists(_filePath))
            {
                return new List<RptProfile>();
            }

            var json = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<RptProfile>();
            }

            var profiles = JsonSerializer.Deserialize<List<RptProfile>>(json);
            if (profiles == null)
            {
                throw new InvalidDataException($"Profile file '{_filePath}' deserialized to null.");
            }
            return profiles;
        }

        /// <summary>
        /// Strictly loads and validates profiles.json — throws on missing file, invalid JSON,
        /// duplicate IDs, or any incomplete profile (zero silent fallback).
        /// </summary>
        public List<RptProfile> LoadProfilesStrict()
        {
            if (!File.Exists(_filePath))
            {
                throw new FileNotFoundException($"Profile configuration file not found: '{_filePath}'.", _filePath);
            }

            List<RptProfile> profiles;
            try
            {
                string json = File.ReadAllText(_filePath);
                if (string.IsNullOrWhiteSpace(json))
                    throw new InvalidDataException($"Profile file '{_filePath}' is empty.");

                profiles = JsonSerializer.Deserialize<List<RptProfile>>(json)
                    ?? throw new InvalidDataException($"Profile file '{_filePath}' deserialized to null.");
            }
            catch (JsonException jex)
            {
                throw new InvalidDataException($"Profile file '{_filePath}' contains invalid JSON: {jex.Message}", jex);
            }

            var errors = DispatchPolicy.ValidateAllProfiles(profiles);
            if (errors.Count > 0)
            {
                throw new InvalidDataException($"Profile configuration validation failed: {string.Join(" | ", errors)}");
            }

            return profiles;
        }

        /// <summary>
        /// Writes profiles.json atomically via a temp file + overwrite move so background workers
        /// never read a partially written JSON file.
        /// </summary>
        public void SaveProfiles(List<RptProfile> profiles)
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true });
            string tempPath = $"{_filePath}.tmp.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _filePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }
}
