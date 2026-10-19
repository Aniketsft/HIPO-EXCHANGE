using System;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AutoEmailer
{
    public class PendingEmail
    {
        public long Id { get; set; }
        public string FilePath { get; set; } = "";
        public string ProfileId { get; set; } = "";
        public string EmailAddress { get; set; } = "";
        public string DocumentNumber { get; set; } = "";
        public string CompanyName { get; set; } = "";
        public string MetadataJson { get; set; } = "";

        public Dictionary<string, string> GetMetadata()
        {
            if (string.IsNullOrWhiteSpace(MetadataJson))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(MetadataJson)
                       ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public class QueueEngine
    {
        private readonly string _connectionString;

        public QueueEngine(string? connectionString = null)
        {
            _connectionString = string.IsNullOrWhiteSpace(connectionString)
                ? $"Data Source={Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hipodoc.db")}"
                : connectionString;
            InitializeDatabase();
        }

        private void InitializeDatabase()
        {
            using (var connection = new SqliteConnection(_connectionString))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = @"
                    CREATE TABLE IF NOT EXISTS PendingEmails (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FilePath TEXT NOT NULL,
                        ProfileId TEXT NOT NULL,
                        EmailAddress TEXT NOT NULL,
                        DocumentNumber TEXT,
                        CompanyName TEXT,
                        MetadataJson TEXT
                    )";
                command.ExecuteNonQuery();

                EnsureColumnExists(connection, "PendingEmails", "DocumentNumber", "TEXT");
                EnsureColumnExists(connection, "PendingEmails", "CompanyName", "TEXT");
                EnsureColumnExists(connection, "PendingEmails", "MetadataJson", "TEXT");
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
                alterCmd.ExecuteNonQuery();
            }
        }

        public void AddPendingEmail(
            string filePath,
            string profileId,
            string emailAddress,
            string documentNumber = "",
            string companyName = "",
            Dictionary<string, string>? metadata = null)
        {
            string metadataJson = (metadata != null && metadata.Count > 0)
                ? JsonSerializer.Serialize(metadata)
                : "";

            using (var connection = new SqliteConnection(_connectionString))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = @"
                    INSERT INTO PendingEmails (FilePath, ProfileId, EmailAddress, DocumentNumber, CompanyName, MetadataJson)
                    VALUES ($filePath, $profileId, $emailAddress, $documentNumber, $companyName, $metadataJson)";
                command.Parameters.AddWithValue("$filePath", filePath);
                command.Parameters.AddWithValue("$profileId", profileId);
                command.Parameters.AddWithValue("$emailAddress", emailAddress);
                command.Parameters.AddWithValue("$documentNumber", documentNumber ?? "");
                command.Parameters.AddWithValue("$companyName", companyName ?? "");
                command.Parameters.AddWithValue("$metadataJson", metadataJson);
                command.ExecuteNonQuery();
            }
        }

        public List<PendingEmail> GetPendingEmails()
        {
            var results = new List<PendingEmail>();
            using (var connection = new SqliteConnection(_connectionString))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = "SELECT Id, FilePath, ProfileId, EmailAddress, DocumentNumber, CompanyName, MetadataJson FROM PendingEmails";

                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        results.Add(new PendingEmail
                        {
                            Id = reader.GetInt64(0),
                            FilePath = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            ProfileId = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            EmailAddress = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            DocumentNumber = reader.IsDBNull(4) ? "" : reader.GetString(4),
                            CompanyName = reader.IsDBNull(5) ? "" : reader.GetString(5),
                            MetadataJson = reader.IsDBNull(6) ? "" : reader.GetString(6)
                        });
                    }
                }
            }
            return results;
        }

        public void RemoveRecord(long id)
        {
            using (var connection = new SqliteConnection(_connectionString))
            {
                connection.Open();
                var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM PendingEmails WHERE Id = $id";
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
        }
    }
}
