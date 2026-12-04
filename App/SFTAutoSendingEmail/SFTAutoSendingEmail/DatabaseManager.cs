using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace AutoEmailer
{
    public static class DatabaseManager
    {
        private static readonly object _initLock = new object();
        private static bool _isInitialized = false;

        public static string DatabasePath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hipodoc.db");
        public static string ConnectionString => $"Data Source={DatabasePath};Mode=ReadWriteCreate;Cache=Shared;";

        public static void InitializeDatabase()
        {
            if (_isInitialized) return;

            lock (_initLock)
            {
                if (_isInitialized) return;

                string dir = Path.GetDirectoryName(DatabasePath)!;
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                InitializeSchema(ConnectionString);
                WarnIfLegacyDatabasePresent();

                _isInitialized = true;
            }
        }

        /// <summary>
        /// Initializes all tables and safe column migrations on the specified SQLite connection string.
        /// Used both for the canonical app database and isolated test databases.
        /// </summary>
        public static void InitializeSchema(string connectionString)
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();

            using (var pragmaCmd = connection.CreateCommand())
            {
                pragmaCmd.CommandText = @"
                    PRAGMA wal_checkpoint(TRUNCATE);
                    PRAGMA journal_mode = DELETE;
                    PRAGMA busy_timeout = 5000;
                    PRAGMA synchronous = NORMAL;
                ";
                pragmaCmd.ExecuteNonQuery();
            }

            using (var schemaCmd = connection.CreateCommand())
            {
                schemaCmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS SystemState (
                        Id INTEGER PRIMARY KEY,
                        LastHeartbeat TEXT,
                        EngineCommand TEXT,
                        CurrentStatus TEXT,
                        InputFolder TEXT,
                        OutputFolder TEXT,
                        WorkerPid INTEGER DEFAULT 0,
                        DispatchMode TEXT DEFAULT 'LIVE',
                        TestRedirectEmail TEXT DEFAULT ''
                    );

                    CREATE TABLE IF NOT EXISTS LicenseAudit (
                        Key TEXT PRIMARY KEY,
                        Val TEXT
                    );

                    CREATE TABLE IF NOT EXISTS PendingEmails (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FilePath TEXT NOT NULL,
                        BatchId TEXT DEFAULT '',
                        SiteCode TEXT DEFAULT '',
                        ProfileId TEXT NOT NULL,
                        EmailAddress TEXT NOT NULL,
                        DocumentNumber TEXT,
                        CompanyName TEXT,
                        MetadataJson TEXT,
                        Status TEXT DEFAULT 'PENDING',
                        RetryCount INTEGER DEFAULT 0,
                        MaxRetries INTEGER DEFAULT 3,
                        NextRetryUtc TEXT DEFAULT '',
                        LastErrorCode TEXT DEFAULT '',
                        LastErrorMessage TEXT DEFAULT '',
                        CreatedUtc TEXT DEFAULT ''
                    );

                    CREATE TABLE IF NOT EXISTS FailedEmails (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FilePath TEXT NOT NULL,
                        SiteCode TEXT DEFAULT '',
                        ProfileType TEXT NOT NULL,
                        EmailAddress TEXT DEFAULT '',
                        DocumentNumber TEXT DEFAULT '',
                        FailedStage TEXT,
                        ErrorCode TEXT,
                        FailureReason TEXT,
                        RetryCount INTEGER DEFAULT 0,
                        IsPermanent INTEGER DEFAULT 1,
                        AddedDate DATETIME NOT NULL
                    );
                ";
                schemaCmd.ExecuteNonQuery();
            }

            // Safe forward migrations for existing databases
            EnsureColumnExists(connection, "SystemState", "InputFolder", "TEXT");
            EnsureColumnExists(connection, "SystemState", "OutputFolder", "TEXT");
            EnsureColumnExists(connection, "SystemState", "WorkerPid", "INTEGER DEFAULT 0");
            EnsureColumnExists(connection, "SystemState", "DispatchMode", "TEXT DEFAULT 'LIVE'");
            EnsureColumnExists(connection, "SystemState", "TestRedirectEmail", "TEXT DEFAULT ''");

            EnsureColumnExists(connection, "PendingEmails", "BatchId", "TEXT DEFAULT ''");
            EnsureColumnExists(connection, "PendingEmails", "SiteCode", "TEXT DEFAULT ''");
            EnsureColumnExists(connection, "PendingEmails", "DocumentNumber", "TEXT");
            EnsureColumnExists(connection, "PendingEmails", "CompanyName", "TEXT");
            EnsureColumnExists(connection, "PendingEmails", "MetadataJson", "TEXT");
            EnsureColumnExists(connection, "PendingEmails", "Status", "TEXT DEFAULT 'PENDING'");
            EnsureColumnExists(connection, "PendingEmails", "RetryCount", "INTEGER DEFAULT 0");
            EnsureColumnExists(connection, "PendingEmails", "MaxRetries", "INTEGER DEFAULT 3");
            EnsureColumnExists(connection, "PendingEmails", "NextRetryUtc", "TEXT DEFAULT ''");
            EnsureColumnExists(connection, "PendingEmails", "LastErrorCode", "TEXT DEFAULT ''");
            EnsureColumnExists(connection, "PendingEmails", "LastErrorMessage", "TEXT DEFAULT ''");
            EnsureColumnExists(connection, "PendingEmails", "CreatedUtc", "TEXT DEFAULT ''");

            EnsureColumnExists(connection, "FailedEmails", "SiteCode", "TEXT DEFAULT ''");
            EnsureColumnExists(connection, "FailedEmails", "EmailAddress", "TEXT DEFAULT ''");
            EnsureColumnExists(connection, "FailedEmails", "DocumentNumber", "TEXT DEFAULT ''");
            EnsureColumnExists(connection, "FailedEmails", "FailedStage", "TEXT");
            EnsureColumnExists(connection, "FailedEmails", "ErrorCode", "TEXT");
            EnsureColumnExists(connection, "FailedEmails", "FailureReason", "TEXT");
            EnsureColumnExists(connection, "FailedEmails", "RetryCount", "INTEGER DEFAULT 0");
            EnsureColumnExists(connection, "FailedEmails", "IsPermanent", "INTEGER DEFAULT 1");

            using (var seedCmd = connection.CreateCommand())
            {
                seedCmd.CommandText = @"
                    INSERT OR IGNORE INTO SystemState (Id, LastHeartbeat, EngineCommand, CurrentStatus, InputFolder, OutputFolder, WorkerPid, DispatchMode, TestRedirectEmail)
                    VALUES (1, '', 'STOP', 'OFFLINE', '', '', 0, 'LIVE', '');
                ";
                seedCmd.ExecuteNonQuery();
            }
        }

        private static void EnsureColumnExists(SqliteConnection connection, string tableName, string columnName, string columnType)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({tableName})";
            using var reader = cmd.ExecuteReader();
            bool exists = false;
            while (reader.Read())
            {
                if (reader.GetString(1).Equals(columnName, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
            reader.Close();

            if (!exists)
            {
                using var alterCmd = connection.CreateCommand();
                alterCmd.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnType}";
                try
                {
                    alterCmd.ExecuteNonQuery();
                }
                catch
                {
                    // Ignore if added concurrently
                }
            }
        }

        /// <summary>
        /// Zero-fallback safety: never silently auto-import PendingEmails from legacy DB files
        /// (which could re-dispatch stale or test emails). Only log a warning for operator awareness.
        /// </summary>
        private static void WarnIfLegacyDatabasePresent()
        {
            try
            {
                string[] potentialLegacyPaths = new[]
                {
                    Path.Combine(Environment.CurrentDirectory, "hipodoc.db"),
                    Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "hipodoc.db"))
                };

                foreach (var legacyPath in potentialLegacyPaths)
                {
                    if (File.Exists(legacyPath) && !string.Equals(Path.GetFullPath(legacyPath), Path.GetFullPath(DatabasePath), StringComparison.OrdinalIgnoreCase))
                    {
                        HipodocLogger.Warn("DatabaseManager",
                            $"Detected legacy database at '{legacyPath}'. Automatic queue migration is disabled for safety; review and remove manually if unused.");
                    }
                }
            }
            catch
            {
                // Non-fatal diagnostic check
            }
        }
    }
}
