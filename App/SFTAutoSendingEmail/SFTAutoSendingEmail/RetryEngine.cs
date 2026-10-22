using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using System.IO;

namespace AutoEmailer
{
    public class FailedEmailRecord
    {
        public int Id { get; set; }
        public string FilePath { get; set; } = "";
        public string ProfileType { get; set; } = "";
        public string FailedStage { get; set; } = "";
        public string ErrorCode { get; set; } = "";
        public string FailureReason { get; set; } = "";
        public DateTime AddedDate { get; set; }
    }

    public static class RetryEngine
    {
        private static string DbPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hipodoc.db");
        private static string ConnectionString => $"Data Source={DbPath}";
        
        static RetryEngine()
        {
            InitializeDatabase();
        }

        private static void InitializeDatabase()
        {
            using (var connection = new SqliteConnection(ConnectionString))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = @"
                    CREATE TABLE IF NOT EXISTS FailedEmails (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FilePath TEXT NOT NULL,
                        ProfileType TEXT NOT NULL,
                        FailedStage TEXT,
                        ErrorCode TEXT,
                        FailureReason TEXT,
                        AddedDate DATETIME NOT NULL
                    );
                ";
                command.ExecuteNonQuery();

                // Safe migration
                string[] migrations = new[]
                {
                    "ALTER TABLE FailedEmails ADD COLUMN FailedStage TEXT;",
                    "ALTER TABLE FailedEmails ADD COLUMN ErrorCode TEXT;",
                    "ALTER TABLE FailedEmails ADD COLUMN FailureReason TEXT;"
                };
                foreach (var sql in migrations)
                {
                    try
                    {
                        var mCmd = connection.CreateCommand();
                        mCmd.CommandText = sql;
                        mCmd.ExecuteNonQuery();
                    }
                    catch { /* Column already exists */ }
                }
            }
        }

        public static void AddFailed(string filePath, string profileType, string failedStage = "DISPATCH", string errorCode = "", string failureReason = "")
        {
            using (var connection = new SqliteConnection(ConnectionString))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = @"
                    INSERT INTO FailedEmails (FilePath, ProfileType, FailedStage, ErrorCode, FailureReason, AddedDate)
                    VALUES ($filePath, $profileType, $stage, $code, $reason, $addedDate)
                ";
                command.Parameters.AddWithValue("$filePath", filePath);
                command.Parameters.AddWithValue("$profileType", profileType ?? "");
                command.Parameters.AddWithValue("$stage", failedStage ?? "DISPATCH");
                command.Parameters.AddWithValue("$code", errorCode ?? "");
                command.Parameters.AddWithValue("$reason", failureReason ?? "");
                command.Parameters.AddWithValue("$addedDate", DateTime.UtcNow);
                command.ExecuteNonQuery();
            }
        }

        public static List<FailedEmailRecord> GetPendingRetries()
        {
            var records = new List<FailedEmailRecord>();
            using (var connection = new SqliteConnection(ConnectionString))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = "SELECT Id, FilePath, ProfileType, AddedDate FROM FailedEmails";
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        records.Add(new FailedEmailRecord
                        {
                            Id = reader.GetInt32(0),
                            FilePath = reader.GetString(1),
                            ProfileType = reader.GetString(2),
                            AddedDate = reader.GetDateTime(3)
                        });
                    }
                }
            }
            return records;
        }

        public static void RemoveRecord(int id)
        {
            using (var connection = new SqliteConnection(ConnectionString))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM FailedEmails WHERE Id = $id";
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
        }
    }
}
