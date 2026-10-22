using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Timers;

namespace AutoEmailer
{
    public class FolderMonitor
    {
        private readonly PdfProcessor _pdfProcessor;
        private readonly EmailSender _emailSender;
        private readonly string _inputFolder;
        private readonly string _outputFolder;
        private readonly QueueEngine _queueEngine;
        private readonly List<RptProfile> _profiles;
        private System.Timers.Timer _masterTimer;
        private DateTime _lastLicenseCheck = DateTime.UtcNow;

        public event Action<string> OnLog;

        public FolderMonitor(string inputFolder, string outputFolder, List<RptProfile> profiles)
        {
            _inputFolder = inputFolder;
            _outputFolder = outputFolder;
            _profiles = profiles;
            _pdfProcessor = new PdfProcessor();
            _emailSender = new EmailSender(profiles);
            _queueEngine = new QueueEngine();

            _masterTimer = new System.Timers.Timer(10000); // 10 seconds
            _masterTimer.Elapsed += OnMasterTimerElapsed;
        }

        public void Start()
        {
            if (!Directory.Exists(_inputFolder)) Directory.CreateDirectory(_inputFolder);
            if (!Directory.Exists(_outputFolder)) Directory.CreateDirectory(_outputFolder);
            string stagingDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Staging");
            if (!Directory.Exists(stagingDir)) Directory.CreateDirectory(stagingDir);

            Log($"Started monitoring folder: {_inputFolder}");
            _masterTimer.Start();
        }

        public void Stop()
        {
            _masterTimer.Stop();
            Log("Stopped monitoring.");
        }

        private async void OnMasterTimerElapsed(object sender, ElapsedEventArgs e)
        {
            _masterTimer.Stop();
            try
            {
                // Enforce continuous license validation on every ingestion and dispatch cycle
                var licCheck = LicenseValidator.TryValidate();
                if (!licCheck.IsValid)
                {
                    Log($"[CRITICAL] License is invalid ({licCheck.State}): {licCheck.Message}. Aborting folder monitoring.");
                    SystemStateManager.SetCommand("STOP");
                    SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "LICENSE_INVALID");
                    Stop();
                    return;
                }

                // Dynamic Configuration Refresh: Pick up folder paths and profile changes saved in GUI
                try
                {
                    var curState = SystemStateManager.GetState();
                    if (!string.IsNullOrWhiteSpace(curState.InputFolder) && Directory.Exists(curState.InputFolder))
                        _inputFolder = curState.InputFolder;
                    if (!string.IsNullOrWhiteSpace(curState.OutputFolder))
                        _outputFolder = curState.OutputFolder;

                    var profileManager = new ProfileManager();
                    var latestProfiles = profileManager.LoadProfiles();
                    if (latestProfiles != null && latestProfiles.Count > 0)
                    {
                        _profiles.Clear();
                        _profiles.AddRange(latestProfiles);
                    }
                }
                catch (Exception profEx)
                {
                    HipodocLogger.Warn("FolderMonitor", $"Could not refresh config: {profEx.Message}");
                }

                // Phase 1: Ingestion
                if (Directory.Exists(_inputFolder))
                {
                    var pdfFiles = Directory.GetFiles(_inputFolder, "*.pdf");
                    foreach (var file in pdfFiles)
                    {
                        try
                        {
                            using (FileStream fs = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
                            {
                            }
                        }
                        catch (IOException)
                        {
                            HipodocLogger.LogStage("WARN", "INGESTION", "SYSTEM", Path.GetFileName(file), "", "LOCKED", "FILE-LOCKED",
                                $"File '{Path.GetFileName(file)}' is locked by Sage X3 (still writing). Skipping until complete.");
                            continue;
                        }

                        try
                        {
                            HipodocLogger.LogStage("INFO", "INGESTION", "SYSTEM", Path.GetFileName(file), "", "PROCESSING", "",
                                $"Ingesting PDF batch: {Path.GetFileName(file)}");
                            _pdfProcessor.ProcessBatchPdf(file, _profiles, _queueEngine);
                        }
                        catch (Exception ex)
                        {
                            HipodocLogger.LogStage("ERROR", "PARSING", "SYSTEM", Path.GetFileName(file), "", "FAILED", "PARSE-ERROR",
                                $"Error parsing PDF batch '{Path.GetFileName(file)}': {ex.Message}");
                            try
                            {
                                string failedPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Failed");
                                if (!Directory.Exists(failedPath)) Directory.CreateDirectory(failedPath);
                                string destFile = Path.Combine(failedPath, Path.GetFileName(file));
                                if (File.Exists(destFile)) File.Delete(destFile);
                                File.Move(file, destFile);

                                RetryEngine.AddFailed(destFile, "BATCH", "PARSING", "PARSE-ERROR", ex.Message);
                            }
                            catch (Exception moveEx)
                            {
                                HipodocLogger.LogStage("ERROR", "QUARANTINE", "SYSTEM", Path.GetFileName(file), "", "FAILED", "MOVE-ERROR",
                                    $"Could not move failed file to quarantine: {moveEx.Message}");
                            }
                        }
                    }
                }

                // Phase 2: Dispatch
                var pending = _queueEngine.GetPendingEmails();
                if (pending == null || pending.Count == 0) return;

                var grouped = pending
                    .Where(p => !string.IsNullOrEmpty(p.EmailAddress))
                    .GroupBy(p => new { p.EmailAddress, p.ProfileId })
                    .ToList();

                foreach (var group in grouped)
                {
                    bool success = false;
                    string lastError = "";
                    try
                    {
                        var groupList = group.ToList();
                        await _emailSender.SendQueueEmailsAsync(groupList);
                        success = true;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex.Message;
                    }

                    string destDir = success
                        ? Path.Combine(_outputFolder, "Archive", DateTime.Now.ToString("yyyy-MM-dd"))
                        : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Failed");

                    if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir);

                    foreach (var record in group)
                    {
                        try
                        {
                            if (File.Exists(record.FilePath))
                            {
                                string destFile = Path.Combine(destDir, Path.GetFileName(record.FilePath));
                                if (File.Exists(destFile)) File.Delete(destFile);
                                File.Move(record.FilePath, destFile);

                                if (!success)
                                {
                                    RetryEngine.AddFailed(destFile, record.ProfileId, "DISPATCH", "DISPATCH-FAILED", lastError);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Log($"Error moving file {record.FilePath}: {ex.Message}");
                        }
                        finally
                        {
                            _queueEngine.RemoveRecord(record.Id);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Error in master timer: {ex.Message}");
            }
            finally
            {
                _masterTimer.Start();
            }
        }

        private void Log(string message)
        {
            OnLog?.Invoke($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}");
            HipodocLogger.Info("FolderMonitor", message);
        }
    }
}
