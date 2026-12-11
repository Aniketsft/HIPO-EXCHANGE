using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AutoEmailer
{
    public class SystemState
    {
        public int Id { get; set; }
        public string LastHeartbeat { get; set; } = string.Empty;
        public string EngineCommand { get; set; } = string.Empty;
        public string CurrentStatus { get; set; } = string.Empty;
        public string InputFolder { get; set; } = string.Empty;
        public string OutputFolder { get; set; } = string.Empty;
        public int WorkerPid { get; set; } = 0;
        public string DispatchMode { get; set; } = "LIVE";
        public string TestRedirectEmail { get; set; } = string.Empty;
    }

    public static class SystemStateManager
    {
        private static string GetConnectionString()
        {
            return DatabaseManager.ConnectionString;
        }

        public static void InitializeDatabase()
        {
            DatabaseManager.InitializeDatabase();
        }

        public static SystemState GetState()
        {
            InitializeDatabase();
            var state = new SystemState { Id = 1 };
            using var connection = new SqliteConnection(GetConnectionString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT LastHeartbeat, EngineCommand, CurrentStatus, InputFolder, OutputFolder,
                       WorkerPid, COALESCE(DispatchMode, 'LIVE'), COALESCE(TestRedirectEmail, '')
                FROM SystemState WHERE Id = 1";
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                state.LastHeartbeat = reader.IsDBNull(0) ? "" : reader.GetString(0);
                state.EngineCommand = reader.IsDBNull(1) ? "" : reader.GetString(1);
                state.CurrentStatus = reader.IsDBNull(2) ? "" : reader.GetString(2);
                state.InputFolder = reader.IsDBNull(3) ? "" : reader.GetString(3);
                state.OutputFolder = reader.IsDBNull(4) ? "" : reader.GetString(4);
                state.WorkerPid = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
                state.DispatchMode = reader.IsDBNull(6) ? "LIVE" : reader.GetString(6);
                state.TestRedirectEmail = reader.IsDBNull(7) ? "" : reader.GetString(7);
            }
            return state;
        }

        public static void SetCommand(string commandStr)
        {
            InitializeDatabase();
            using var connection = new SqliteConnection(GetConnectionString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE SystemState SET EngineCommand = @cmd WHERE Id = 1";
            command.Parameters.AddWithValue("@cmd", commandStr);
            command.ExecuteNonQuery();
        }

        public static void SaveFolders(string inputFolder, string outputFolder)
        {
            InitializeDatabase();
            using var connection = new SqliteConnection(GetConnectionString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE SystemState SET InputFolder = @in, OutputFolder = @out WHERE Id = 1";
            command.Parameters.AddWithValue("@in", inputFolder ?? "");
            command.Parameters.AddWithValue("@out", outputFolder ?? "");
            command.ExecuteNonQuery();
        }

        public static void SaveDispatchSettings(DispatchMode mode, string testRedirectEmail)
        {
            InitializeDatabase();
            using var connection = new SqliteConnection(GetConnectionString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE SystemState SET DispatchMode = @mode, TestRedirectEmail = @testEmail WHERE Id = 1";
            command.Parameters.AddWithValue("@mode", DispatchPolicy.ToDbString(mode));
            command.Parameters.AddWithValue("@testEmail", (testRedirectEmail ?? "").Trim());
            command.ExecuteNonQuery();
        }

        public static void SetHeartbeatAndStatus(string heartbeat, string status, int workerPid = 0)
        {
            InitializeDatabase();
            using var connection = new SqliteConnection(GetConnectionString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE SystemState SET LastHeartbeat = @hb, CurrentStatus = @st, WorkerPid = CASE WHEN @pid > 0 THEN @pid ELSE WorkerPid END WHERE Id = 1";
            command.Parameters.AddWithValue("@hb", heartbeat);
            command.Parameters.AddWithValue("@st", status);
            command.Parameters.AddWithValue("@pid", workerPid);
            command.ExecuteNonQuery();
        }

        public static void SetOffline(string status = "OFFLINE")
        {
            InitializeDatabase();
            using var connection = new SqliteConnection(GetConnectionString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE SystemState SET LastHeartbeat = '', CurrentStatus = @st, WorkerPid = 0 WHERE Id = 1";
            command.Parameters.AddWithValue("@st", status);
            command.ExecuteNonQuery();
        }

        public static bool IsWorkerOnline(SystemState state, DateTime? nowOverride = null, Func<int, bool>? isProcessAliveCheck = null)
        {
            if (state == null) return false;
            if (string.Equals(state.CurrentStatus, "OFFLINE", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!DateTime.TryParse(state.LastHeartbeat, out DateTime hb))
                return false;

            DateTime now = nowOverride ?? DateTime.Now;
            if ((now - hb).TotalSeconds > 30)
                return false;

            if (state.WorkerPid > 0)
            {
                if (isProcessAliveCheck != null)
                {
                    return isProcessAliveCheck(state.WorkerPid);
                }

                try
                {
                    using var proc = System.Diagnostics.Process.GetProcessById(state.WorkerPid);
                    if (proc.HasExited) return false;
                }
                catch (ArgumentException)
                {
                    // Process with this PID no longer exists
                    return false;
                }
                catch
                {
                    // Access denied (e.g. elevated Windows Service under LocalSystem) — trust fresh heartbeat
                }
            }

            return true;
        }

        private static readonly byte[] ClockAuditHmacKey =
            SHA256.HashData(Encoding.UTF8.GetBytes(LicenseValidator.EmbeddedPublicKeyPem + "|HIPODocs.ClockAudit.v1"));

        public static bool IsClockRollbackDetected(
            out string message,
            DateTime? utcNowOverride = null,
            string? customConnectionString = null,
            string? customMirrorPath = null)
        {
            message = "";
            DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
            DateTime? maxRecordedUtc = null;

            // 1. Read verified timestamp from SQLite LicenseAudit
            try
            {
                if (string.IsNullOrWhiteSpace(customConnectionString))
                    InitializeDatabase();

                using var connection = new SqliteConnection(customConnectionString ?? GetConnectionString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT Val FROM LicenseAudit WHERE Key = 'LastVerifiedUtc'";
                var val = command.ExecuteScalar()?.ToString();
                if (!string.IsNullOrEmpty(val) && DateTime.TryParse(
                    val,
                    null,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                    out var dbUtc))
                {
                    maxRecordedUtc = dbUtc;
                }
            }
            catch
            {
                // Continue to check mirrored watermark even if DB is temporarily unavailable or recreated
            }

            // 2. Read verified timestamp from signed mirror file (survives hipodoc.db deletion)
            string mirrorPath = string.IsNullOrWhiteSpace(customMirrorPath)
                ? AppPaths.LicenseAuditMirrorPath
                : customMirrorPath;

            var mirroredUtc = ReadSignedClockMirror(mirrorPath);
            if (mirroredUtc.HasValue && (!maxRecordedUtc.HasValue || mirroredUtc.Value > maxRecordedUtc.Value))
            {
                maxRecordedUtc = mirroredUtc.Value;
            }

            if (maxRecordedUtc.HasValue && nowUtc < maxRecordedUtc.Value.AddHours(-2))
            {
                message = $"System clock anomaly detected. Current time ({nowUtc:yyyy-MM-dd HH:mm} UTC) is earlier than previous verified run ({maxRecordedUtc.Value:yyyy-MM-dd HH:mm} UTC). Please correct your system clock.";
                return true;
            }

            return false;
        }

        public static void RecordLicenseVerifiedTime(
            DateTime? utcNowOverride = null,
            string? customConnectionString = null,
            string? customMirrorPath = null)
        {
            DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
            string iso = nowUtc.ToString("o");

            try
            {
                if (string.IsNullOrWhiteSpace(customConnectionString))
                    InitializeDatabase();

                using var connection = new SqliteConnection(customConnectionString ?? GetConnectionString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = @"
                    INSERT INTO LicenseAudit (Key, Val) VALUES ('LastVerifiedUtc', @val)
                    ON CONFLICT(Key) DO UPDATE SET Val = @val;
                ";
                command.Parameters.AddWithValue("@val", iso);
                command.ExecuteNonQuery();
            }
            catch
            {
            }

            string mirrorPath = string.IsNullOrWhiteSpace(customMirrorPath)
                ? AppPaths.LicenseAuditMirrorPath
                : customMirrorPath;
            WriteSignedClockMirror(mirrorPath, nowUtc);
        }

        private static void WriteSignedClockMirror(string mirrorPath, DateTime utcTime)
        {
            try
            {
                // Never regress the mirror timestamp backwards
                var existing = ReadSignedClockMirror(mirrorPath);
                if (existing.HasValue && existing.Value >= utcTime)
                    return;

                string? dir = Path.GetDirectoryName(mirrorPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string iso = utcTime.ToString("o");
                string sig = ComputeClockHmac(iso);
                File.WriteAllText(mirrorPath, $"{iso}|{sig}");
            }
            catch
            {
                // Non-fatal if read-only media
            }
        }

        private static DateTime? ReadSignedClockMirror(string mirrorPath)
        {
            try
            {
                if (!File.Exists(mirrorPath)) return null;
                string content = File.ReadAllText(mirrorPath).Trim();
                int sep = content.IndexOf('|');
                if (sep <= 0 || sep >= content.Length - 1) return null;

                string iso = content.Substring(0, sep);
                string sig = content.Substring(sep + 1);
                string expected = ComputeClockHmac(iso);

                if (!CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(sig),
                        Encoding.UTF8.GetBytes(expected)))
                {
                    return null;
                }

                if (DateTime.TryParse(
                    iso,
                    null,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                    out var parsed))
                {
                    return parsed;
                }
            }
            catch
            {
            }
            return null;
        }

        private static string ComputeClockHmac(string payload)
        {
            using var hmac = new HMACSHA256(ClockAuditHmacKey);
            byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
            return Convert.ToHexString(hash);
        }
    }
}
