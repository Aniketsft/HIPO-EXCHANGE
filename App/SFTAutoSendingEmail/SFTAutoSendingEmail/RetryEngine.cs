using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace AutoEmailer
{
    public class FailedEmailRecord
    {
        public int Id { get; set; }
        public string FilePath { get; set; } = "";
        public string SiteCode { get; set; } = "";
        public string ProfileType { get; set; } = "";
        public string EmailAddress { get; set; } = "";
        public string DocumentNumber { get; set; } = "";
        public string FailedStage { get; set; } = "";
        public string ErrorCode { get; set; } = "";
        public string FailureReason { get; set; } = "";
        public int RetryCount { get; set; }
        public bool IsPermanent { get; set; } = true;
        public DateTime AddedDate { get; set; }
    }

    /// <summary>
    /// Dead-letter audit log for permanently failed or retry-exhausted items.
    /// Records stored here are terminal (never auto-retried infinitely).
    /// </summary>
    public static class RetryEngine
    {
        private static string ConnectionString => DatabaseManager.ConnectionString;

        public static void InitializeDatabase()
        {
            DatabaseManager.InitializeDatabase();
        }

        private static string ResolveAndInitializeConnection(string? customConnectionString)
        {
            if (string.IsNullOrWhiteSpace(customConnectionString))
            {
                DatabaseManager.InitializeDatabase();
                return ConnectionString;
            }

            DatabaseManager.InitializeSchema(customConnectionString);
            return customConnectionString;
        }

        public static void AddFailed(
            string filePath,
            string profileType,
            string failedStage = "DISPATCH",
            string errorCode = "",
            string failureReason = "")
        {
            RecordDeadLetter(
                filePath: filePath,
                siteCode: "",
                profileType: profileType,
                emailAddress: "",
                documentNumber: "",
                failedStage: failedStage,
                errorCode: errorCode,
                failureReason: failureReason,
                retryCount: 0,
                isPermanent: true);
        }

        public static void RecordDeadLetter(
            string filePath,
            string siteCode,
            string profileType,
            string emailAddress,
            string documentNumber,
            string failedStage,
            string errorCode,
            string failureReason,
            int retryCount = 0,
            bool isPermanent = true,
            string? customConnectionString = null)
        {
            string connStr = ResolveAndInitializeConnection(customConnectionString);

            using var connection = new SqliteConnection(connStr);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO FailedEmails (
                    FilePath, SiteCode, ProfileType, EmailAddress, DocumentNumber,
                    FailedStage, ErrorCode, FailureReason, RetryCount, IsPermanent, AddedDate
                )
                VALUES (
                    $filePath, $siteCode, $profileType, $emailAddress, $docNo,
                    $stage, $code, $reason, $retryCount, $isPermanent, $addedDate
                )";
            command.Parameters.AddWithValue("$filePath", filePath ?? "");
            command.Parameters.AddWithValue("$siteCode", siteCode ?? "");
            command.Parameters.AddWithValue("$profileType", profileType ?? "");
            command.Parameters.AddWithValue("$emailAddress", emailAddress ?? "");
            command.Parameters.AddWithValue("$docNo", documentNumber ?? "");
            command.Parameters.AddWithValue("$stage", failedStage ?? "DISPATCH");
            command.Parameters.AddWithValue("$code", errorCode ?? "");
            command.Parameters.AddWithValue("$reason", failureReason ?? "");
            command.Parameters.AddWithValue("$retryCount", retryCount);
            command.Parameters.AddWithValue("$isPermanent", isPermanent ? 1 : 0);
            command.Parameters.AddWithValue("$addedDate", DateTime.UtcNow);
            command.ExecuteNonQuery();
        }

        public static List<FailedEmailRecord> GetDeadLetters(string? customConnectionString = null)
        {
            string connStr = ResolveAndInitializeConnection(customConnectionString);

            var records = new List<FailedEmailRecord>();
            using var connection = new SqliteConnection(connStr);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT Id, FilePath, SiteCode, ProfileType, EmailAddress, DocumentNumber,
                       FailedStage, ErrorCode, FailureReason, RetryCount, IsPermanent, AddedDate
                FROM FailedEmails
                ORDER BY Id DESC";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                records.Add(new FailedEmailRecord
                {
                    Id = reader.GetInt32(0),
                    FilePath = reader.IsDBNull(1) ? "" : reader.GetString(1),
                    SiteCode = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    ProfileType = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    EmailAddress = reader.IsDBNull(4) ? "" : reader.GetString(4),
                    DocumentNumber = reader.IsDBNull(5) ? "" : reader.GetString(5),
                    FailedStage = reader.IsDBNull(6) ? "" : reader.GetString(6),
                    ErrorCode = reader.IsDBNull(7) ? "" : reader.GetString(7),
                    FailureReason = reader.IsDBNull(8) ? "" : reader.GetString(8),
                    RetryCount = reader.IsDBNull(9) ? 0 : reader.GetInt32(9),
                    IsPermanent = reader.IsDBNull(10) || reader.GetInt32(10) != 0,
                    AddedDate = reader.IsDBNull(11) ? DateTime.MinValue : reader.GetDateTime(11)
                });
            }
            return records;
        }

        public static List<FailedEmailRecord> GetPendingRetries() => GetDeadLetters();

        public static void RemoveRecord(int id, string? customConnectionString = null)
        {
            string connStr = ResolveAndInitializeConnection(customConnectionString);
            using var connection = new SqliteConnection(connStr);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM FailedEmails WHERE Id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }
}
