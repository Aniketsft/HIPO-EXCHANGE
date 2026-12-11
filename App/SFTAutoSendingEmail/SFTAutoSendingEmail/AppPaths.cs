using System;
using System.IO;

namespace AutoEmailer
{
    /// <summary>
    /// Resolves the shared writable data directory for HIPO Docs (hipodoc.db, profiles.json,
    /// license.key, Logs, Staging). Uses C:\ProgramData\HIPO\HIPODocs when installed under
    /// Program Files so non-admin GUI users and the Windows Service share identical state
    /// without UAC VirtualStore splits, while keeping BaseDirectory for portable/dev deployments.
    /// </summary>
    public static class AppPaths
    {
        public const string DataDirEnvVar = "HIPODOCS_DATA_DIR";

        public static string DataDirectory => ResolveDataDirectory(
            AppDomain.CurrentDomain.BaseDirectory,
            Environment.GetEnvironmentVariable(DataDirEnvVar),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));

        public static string ResolveDataDirectory(
            string baseDirectory,
            string? envOverride,
            string programDataRoot,
            params string[] programFilesRoots)
        {
            if (!string.IsNullOrWhiteSpace(envOverride))
            {
                return Path.GetFullPath(envOverride.Trim());
            }

            string normalizedBase = NormalizeDir(baseDirectory);
            if (!string.IsNullOrEmpty(normalizedBase) && !string.IsNullOrWhiteSpace(programDataRoot))
            {
                foreach (var pfRoot in programFilesRoots)
                {
                    string normalizedPf = NormalizeDir(pfRoot);
                    if (!string.IsNullOrEmpty(normalizedPf) &&
                        normalizedBase.StartsWith(normalizedPf, StringComparison.OrdinalIgnoreCase))
                    {
                        return Path.Combine(programDataRoot, "HIPO", "HIPODocs");
                    }
                }
            }

            return string.IsNullOrWhiteSpace(baseDirectory)
                ? AppDomain.CurrentDomain.BaseDirectory
                : baseDirectory;
        }

        public static string DatabasePath => Path.Combine(DataDirectory, "hipodoc.db");
        public static string ProfilesPath => Path.Combine(DataDirectory, "profiles.json");
        public static string LicenseFilePath => Path.Combine(DataDirectory, "license.key");
        public static string LicenseAuditMirrorPath => Path.Combine(DataDirectory, ".hipo_clock.audit");
        public static string LogsDirectory => Path.Combine(DataDirectory, "Logs");
        public static string StagingDirectory => Path.Combine(DataDirectory, "Staging");

        public static void EnsureDataDirectoryExists()
        {
            string dir = DataDirectory;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        private static string NormalizeDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try
            {
                string full = Path.GetFullPath(path.Trim());
                return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            }
            catch
            {
                return "";
            }
        }
    }
}
