using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AutoEmailer
{
    public class LogEntry
    {
        public string Timestamp { get; set; } = "";
        public string Level { get; set; } = "INFO";
        public string Stage { get; set; } = "";
        public string Profile { get; set; } = "";
        public string DocumentNumber { get; set; } = "";
        public string Recipient { get; set; } = "";
        public string Status { get; set; } = "";
        public string ErrorCode { get; set; } = "";
        public string Message { get; set; } = "";
    }

    public static class HipodocLogger
    {
        private static readonly object _lock = new object();
        private static string LogDirectory => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
        private static DateTime _lastCleanup = DateTime.MinValue;

        public static void LogStage(
            string level,
            string stage,
            string profile,
            string docNumber,
            string recipient,
            string status,
            string errorCode,
            string message)
        {
            try
            {
                lock (_lock)
                {
                    if (!Directory.Exists(LogDirectory))
                    {
                        Directory.CreateDirectory(LogDirectory);
                    }

                    // Perform once-daily retention cleanup (purge logs older than 30 days)
                    if ((DateTime.UtcNow - _lastCleanup).TotalHours >= 24)
                    {
                        CleanupOldLogs(30);
                        _lastCleanup = DateTime.UtcNow;
                    }

                    string dateStr = DateTime.Now.ToString("yyyy-MM-dd");
                    string logFile = Path.Combine(LogDirectory, $"log_{dateStr}.json");

                    List<LogEntry> logs = new List<LogEntry>();
                    if (File.Exists(logFile))
                    {
                        string existingContent = File.ReadAllText(logFile);
                        if (!string.IsNullOrWhiteSpace(existingContent))
                        {
                            try
                            {
                                logs = JsonSerializer.Deserialize<List<LogEntry>>(existingContent) ?? new List<LogEntry>();
                            }
                            catch
                            {
                                // Handle bad json format gracefully
                            }
                        }
                    }

                    var entry = new LogEntry
                    {
                        Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        Level = level,
                        Stage = stage,
                        Profile = profile ?? "",
                        DocumentNumber = docNumber ?? "",
                        Recipient = recipient ?? "",
                        Status = status ?? "",
                        ErrorCode = errorCode ?? "",
                        Message = message ?? ""
                    };

                    logs.Add(entry);

                    string newContent = JsonSerializer.Serialize(logs, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(logFile, newContent);

                    // Output to terminal/console for real-time monitoring
                    Console.ForegroundColor = level switch
                    {
                        "BOUNCE" => ConsoleColor.DarkYellow,
                        "ERROR" => ConsoleColor.Red,
                        "WARN" => ConsoleColor.Yellow,
                        "INFO" when status == "SUCCESS" || (message != null && message.Contains("Successfully")) => ConsoleColor.Green,
                        _ => ConsoleColor.Gray
                    };

                    string tag = string.IsNullOrWhiteSpace(errorCode) ? level : $"{level} ({errorCode})";
                    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{tag}] [{stage}] [{profile}] {message}");
                    Console.ResetColor();
                }
            }
            catch
            {
                // Ignore logger internal failure to avoid bringing down pipeline
            }
        }

        private static void CleanupOldLogs(int retentionDays)
        {
            try
            {
                if (!Directory.Exists(LogDirectory)) return;

                var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
                var dirInfo = new DirectoryInfo(LogDirectory);

                // Clean up JSON logs older than retention period
                foreach (var file in dirInfo.GetFiles("log_*.json"))
                {
                    if (file.LastWriteTimeUtc < cutoff)
                    {
                        try { file.Delete(); } catch { }
                    }
                }

                // Clean up any legacy or debug SMTP protocol dump files
                foreach (var file in dirInfo.GetFiles("smtp_protocol_*.log"))
                {
                    try { file.Delete(); } catch { }
                }
            }
            catch
            {
                // Never let cleanup errors disrupt logging
            }
        }

        public static void Log(string level, string profile, string message)
        {
            LogStage(level, "GENERAL", profile, "", "", level == "ERROR" ? "FAILED" : "INFO", "", message);
        }

        public static void Info(string profile, string message) => Log("INFO", profile, message);
        public static void Error(string profile, string message) => Log("ERROR", profile, message);
        public static void Warn(string profile, string message) => Log("WARN", profile, message);
        public static void Bounce(string profile, string docNo, string recipient, string errorCode, string message) =>
            LogStage("BOUNCE", "DISPATCH", profile, docNo, recipient, "BOUNCED", errorCode, message);
    }
}
