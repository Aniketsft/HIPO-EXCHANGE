using System;
using Microsoft.Data.Sqlite;
using System.IO;

namespace AutoEmailer
{
    public class SystemState
    {
        public int Id { get; set; }
        public string LastHeartbeat { get; set; } = string.Empty;
        public string EngineCommand { get; set; } = string.Empty;
        public string CurrentStatus { get; set; } = string.Empty;
    }

    public static class SystemStateManager
    {
        private static string GetConnectionString()
        {
            string dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hipodoc.db");
            return $"Data Source={dbPath}";
        }

        public static void InitializeDatabase()
        {
            using (var connection = new SqliteConnection(GetConnectionString()))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = @"
                    CREATE TABLE IF NOT EXISTS SystemState (
                        Id INTEGER PRIMARY KEY,
                        LastHeartbeat TEXT,
                        EngineCommand TEXT,
                        CurrentStatus TEXT
                    );
                    INSERT OR IGNORE INTO SystemState (Id, LastHeartbeat, EngineCommand, CurrentStatus)
                    VALUES (1, '', 'STOP', 'STOPPED');
                    CREATE TABLE IF NOT EXISTS LicenseAudit (
                        Key TEXT PRIMARY KEY,
                        Val TEXT
                    );
                ";
                command.ExecuteNonQuery();
            }
        }

        public static SystemState GetState()
        {
            InitializeDatabase();
            var state = new SystemState { Id = 1 };
            using (var connection = new SqliteConnection(GetConnectionString()))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = "SELECT LastHeartbeat, EngineCommand, CurrentStatus FROM SystemState WHERE Id = 1";
                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        state.LastHeartbeat = reader.IsDBNull(0) ? "" : reader.GetString(0);
                        state.EngineCommand = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        state.CurrentStatus = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    }
                }
            }
            return state;
        }

        public static void SetCommand(string commandStr)
        {
            InitializeDatabase();
            using (var connection = new SqliteConnection(GetConnectionString()))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = "UPDATE SystemState SET EngineCommand = @cmd WHERE Id = 1";
                command.Parameters.AddWithValue("@cmd", commandStr);
                command.ExecuteNonQuery();
            }
        }

        public static void SetHeartbeatAndStatus(string heartbeat, string status)
        {
            InitializeDatabase();
            using (var connection = new SqliteConnection(GetConnectionString()))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = "UPDATE SystemState SET LastHeartbeat = @hb, CurrentStatus = @st WHERE Id = 1";
                command.Parameters.AddWithValue("@hb", heartbeat);
                command.Parameters.AddWithValue("@st", status);
                command.ExecuteNonQuery();
            }
        }

        public static bool IsClockRollbackDetected(out string message)
        {
            message = "";
            try
            {
                InitializeDatabase();
                using var connection = new SqliteConnection(GetConnectionString());
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = "SELECT Val FROM LicenseAudit WHERE Key = 'LastVerifiedUtc'";
                var val = command.ExecuteScalar()?.ToString();
                if (!string.IsNullOrEmpty(val) && DateTime.TryParse(val, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var lastUtc))
                {
                    // If current system time is rolled back behind last verified time by more than 2 hours
                    if (DateTime.UtcNow < lastUtc.AddHours(-2))
                    {
                        message = $"System clock anomaly detected. Current time ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC) is earlier than previous verified run ({lastUtc:yyyy-MM-dd HH:mm} UTC). Please correct your system clock.";
                        return true;
                    }
                }
            }
            catch
            {
                // Fail-open on DB read error so it doesn't block legitimate users if SQLite is locked
            }
            return false;
        }

        public static void RecordLicenseVerifiedTime()
        {
            try
            {
                InitializeDatabase();
                using var connection = new SqliteConnection(GetConnectionString());
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = @"
                    INSERT INTO LicenseAudit (Key, Val) VALUES ('LastVerifiedUtc', @val)
                    ON CONFLICT(Key) DO UPDATE SET Val = @val;
                ";
                command.Parameters.AddWithValue("@val", DateTime.UtcNow.ToString("o"));
                command.ExecuteNonQuery();
            }
            catch
            {
            }
        }
    }
}
