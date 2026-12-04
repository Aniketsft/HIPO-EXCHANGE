using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AutoEmailer
{
    public class PendingEmail
    {
        public long Id { get; set; }
        public string FilePath { get; set; } = "";
        public string BatchId { get; set; } = "";
        public string SiteCode { get; set; } = "";
        public string ProfileId { get; set; } = "";
        public string EmailAddress { get; set; } = "";
        public string DocumentNumber { get; set; } = "";
        public string CompanyName { get; set; } = "";
        public string MetadataJson { get; set; } = "";
        public string Status { get; set; } = "PENDING";
        public int RetryCount { get; set; } = 0;
        public int MaxRetries { get; set; } = DispatchPolicy.DefaultMaxRetries;
        public string NextRetryUtc { get; set; } = "";
        public string LastErrorCode { get; set; } = "";
        public string LastErrorMessage { get; set; } = "";
        public string CreatedUtc { get; set; } = "";

        public Dictionary<string, string> GetMetadata()
        {
            if (string.IsNullOrWhiteSpace(MetadataJson))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(MetadataJson);
                return raw != null
                    ? new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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

        private const string SelectColumns =
            "Id, FilePath, COALESCE(BatchId, ''), COALESCE(SiteCode, ''), ProfileId, EmailAddress, DocumentNumber, CompanyName, MetadataJson, Status, RetryCount, MaxRetries, NextRetryUtc, LastErrorCode, LastErrorMessage, CreatedUtc";

        public QueueEngine(string? connectionString = null)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                _connectionString = DatabaseManager.ConnectionString;
                DatabaseManager.InitializeDatabase();
            }
            else
            {
                _connectionString = connectionString;
                DatabaseManager.InitializeSchema(_connectionString);
            }
        }

        public void AddPendingEmail(
            string filePath,
            string profileId,
            string emailAddress,
            string documentNumber = "",
            string companyName = "",
            Dictionary<string, string>? metadata = null,
            string siteCode = "",
            int maxRetries = DispatchPolicy.DefaultMaxRetries,
            string batchId = "")
        {
            string metadataJson = (metadata != null && metadata.Count > 0)
                ? JsonSerializer.Serialize(metadata)
                : "";

            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO PendingEmails (
                    FilePath, BatchId, SiteCode, ProfileId, EmailAddress, DocumentNumber, CompanyName, MetadataJson,
                    Status, RetryCount, MaxRetries, NextRetryUtc, LastErrorCode, LastErrorMessage, CreatedUtc
                )
                VALUES (
                    $filePath, $batchId, $siteCode, $profileId, $emailAddress, $documentNumber, $companyName, $metadataJson,
                    'PENDING', 0, $maxRetries, '', '', '', $createdUtc
                )";
            command.Parameters.AddWithValue("$filePath", filePath ?? "");
            command.Parameters.AddWithValue("$batchId", batchId ?? "");
            command.Parameters.AddWithValue("$siteCode", siteCode ?? "");
            command.Parameters.AddWithValue("$profileId", profileId ?? "");
            command.Parameters.AddWithValue("$emailAddress", emailAddress ?? "");
            command.Parameters.AddWithValue("$documentNumber", documentNumber ?? "");
            command.Parameters.AddWithValue("$companyName", companyName ?? "");
            command.Parameters.AddWithValue("$metadataJson", metadataJson);
            command.Parameters.AddWithValue("$maxRetries", Math.Max(0, maxRetries));
            command.Parameters.AddWithValue("$createdUtc", DateTime.UtcNow.ToString("o"));
            command.ExecuteNonQuery();
        }

        public List<PendingEmail> GetPendingEmails()
        {
            return QueryRecords($"SELECT {SelectColumns} FROM PendingEmails ORDER BY Id ASC");
        }

        /// <summary>
        /// Returns due PENDING / RETRY_WAIT records in strict FIFO order (Id ASC).
        /// </summary>
        public List<PendingEmail> GetDuePendingEmails(DateTime utcNow)
        {
            var candidates = QueryRecords(
                $"SELECT {SelectColumns} FROM PendingEmails WHERE COALESCE(Status, 'PENDING') IN ('PENDING', 'RETRY_WAIT') ORDER BY Id ASC");
            return FilterDue(candidates, utcNow);
        }

        /// <summary>
        /// Returns due PENDING records belonging exclusively to one batchId (strict 1-PDF-at-a-time FIFO isolation).
        /// </summary>
        public List<PendingEmail> GetPendingEmailsForBatch(string batchId)
        {
            return QueryRecords(
                $"SELECT {SelectColumns} FROM PendingEmails WHERE COALESCE(Status, 'PENDING') = 'PENDING' AND BatchId = $batchId ORDER BY Id ASC",
                cmd => cmd.Parameters.AddWithValue("$batchId", batchId ?? ""));
        }

        /// <summary>
        /// Returns previously queued PENDING or due RETRY_WAIT records in strict FIFO order.
        /// </summary>
        public List<PendingEmail> GetDueBacklogAndRetries(DateTime utcNow)
        {
            return GetDuePendingEmails(utcNow);
        }

        public List<PendingEmail> GetInterruptedSendingRecords()
        {
            return QueryRecords(
                $"SELECT {SelectColumns} FROM PendingEmails WHERE Status = 'SENDING' ORDER BY Id ASC");
        }

        public void MarkSending(IEnumerable<long> ids)
        {
            var idList = ids.ToList();
            if (idList.Count == 0) return;

            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var tx = connection.BeginTransaction();
            foreach (var id in idList)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE PendingEmails SET Status = 'SENDING' WHERE Id = $id";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        public void MarkRetryWait(long id, int newRetryCount, DateTime nextRetryUtc, string errorCode, string errorMessage)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                UPDATE PendingEmails
                SET Status = 'RETRY_WAIT',
                    RetryCount = $retryCount,
                    NextRetryUtc = $nextRetryUtc,
                    LastErrorCode = $errorCode,
                    LastErrorMessage = $errorMessage
                WHERE Id = $id";
            command.Parameters.AddWithValue("$retryCount", newRetryCount);
            command.Parameters.AddWithValue("$nextRetryUtc", nextRetryUtc.ToUniversalTime().ToString("o"));
            command.Parameters.AddWithValue("$errorCode", errorCode ?? "");
            command.Parameters.AddWithValue("$errorMessage", errorMessage ?? "");
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        public void RemoveRecord(long id)
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM PendingEmails WHERE Id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        private static List<PendingEmail> FilterDue(List<PendingEmail> candidates, DateTime utcNow)
        {
            var due = new List<PendingEmail>();
            foreach (var rec in candidates)
            {
                if (string.Equals(rec.Status, "RETRY_WAIT", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(rec.NextRetryUtc) &&
                        DateTime.TryParse(rec.NextRetryUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var nextUtc))
                    {
                        if (utcNow < nextUtc) continue;
                    }
                }
                due.Add(rec);
            }
            return due;
        }

        private List<PendingEmail> QueryRecords(string sql, Action<SqliteCommand>? bindParams = null)
        {
            var results = new List<PendingEmail>();
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            bindParams?.Invoke(command);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                results.Add(new PendingEmail
                {
                    Id = reader.GetInt64(0),
                    FilePath = reader.IsDBNull(1) ? "" : reader.GetString(1),
                    BatchId = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    SiteCode = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    ProfileId = reader.IsDBNull(4) ? "" : reader.GetString(4),
                    EmailAddress = reader.IsDBNull(5) ? "" : reader.GetString(5),
                    DocumentNumber = reader.IsDBNull(6) ? "" : reader.GetString(6),
                    CompanyName = reader.IsDBNull(7) ? "" : reader.GetString(7),
                    MetadataJson = reader.IsDBNull(8) ? "" : reader.GetString(8),
                    Status = reader.IsDBNull(9) ? "PENDING" : reader.GetString(9),
                    RetryCount = reader.IsDBNull(10) ? 0 : reader.GetInt32(10),
                    MaxRetries = reader.IsDBNull(11) ? DispatchPolicy.DefaultMaxRetries : reader.GetInt32(11),
                    NextRetryUtc = reader.IsDBNull(12) ? "" : reader.GetString(12),
                    LastErrorCode = reader.IsDBNull(13) ? "" : reader.GetString(13),
                    LastErrorMessage = reader.IsDBNull(14) ? "" : reader.GetString(14),
                    CreatedUtc = reader.IsDBNull(15) ? "" : reader.GetString(15)
                });
            }
            return results;
        }
    }
}
