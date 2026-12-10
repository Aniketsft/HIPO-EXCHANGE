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
                ? AppPaths.ProfilesPath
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
            UnprotectSecrets(profiles);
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

                UnprotectSecrets(profiles);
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
        /// never read a partially written JSON file. Sensitive credentials are encrypted via DPAPI on disk
        /// without mutating the caller's in-memory profile objects.
        /// </summary>
        public void SaveProfiles(List<RptProfile> profiles)
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var protectedCopy = CloneWithProtectedSecrets(profiles);
            var json = JsonSerializer.Serialize(protectedCopy, new JsonSerializerOptions { WriteIndented = true });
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

        private static void UnprotectSecrets(List<RptProfile> profiles)
        {
            foreach (var profile in profiles)
            {
                if (profile?.SmtpConfig == null) continue;
                profile.SmtpConfig.Password = SecretProtector.Unprotect(profile.SmtpConfig.Password);
                profile.SmtpConfig.OAuthClientSecret = SecretProtector.Unprotect(profile.SmtpConfig.OAuthClientSecret);
            }
        }

        private static List<RptProfile> CloneWithProtectedSecrets(List<RptProfile> profiles)
        {
            var result = new List<RptProfile>(profiles.Count);
            foreach (var p in profiles)
            {
                if (p == null) continue;
                var smtpClone = p.SmtpConfig != null ? p.SmtpConfig.Clone() : new SmtpConfig();
                smtpClone.Password = SecretProtector.Protect(smtpClone.Password);
                smtpClone.OAuthClientSecret = SecretProtector.Protect(smtpClone.OAuthClientSecret);

                result.Add(new RptProfile
                {
                    Id = p.Id,
                    SmtpConfig = smtpClone,
                    SubjectTemplate = p.SubjectTemplate,
                    HtmlTemplate = p.HtmlTemplate,
                    CC = p.CC,
                    BCC = p.BCC,
                    StaticAttachmentPath = p.StaticAttachmentPath,
                    EnableEncryption = p.EnableEncryption
                });
            }
            return result;
        }
    }
}
