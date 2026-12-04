using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;

namespace AutoEmailer
{
    public class FolderMonitor
    {
        private sealed class HostCircuitState
        {
            public int ConsecutiveFailures { get; set; }
            public DateTime? OpenUntilUtc { get; set; }
            public bool OpenLogged { get; set; }
        }

        private sealed class DispatchPassStats
        {
            public int Sent { get; set; }
            public int RetryScheduled { get; set; }
            public int DeadLettered { get; set; }
            public int CircuitSkipped { get; set; }
        }

        private readonly PdfProcessor _pdfProcessor;
        private readonly EmailSender _emailSender;
        private readonly QueueEngine _queueEngine;
        private readonly ProfileManager _profileManager;
        private readonly List<RptProfile> _profiles;
        private readonly string? _stagingFolderOverride;
        private readonly string? _deadLetterConnectionString;
        private readonly bool _useExternalState;
        private readonly DispatchMode? _overrideDispatchMode;
        private readonly string? _overrideTestRedirectEmail;

        private string _inputFolder;
        private string _outputFolder;
        private System.Timers.Timer _masterTimer;
        private int _cycleRunning = 0;
        private volatile bool _isStopped = false;
        private Task _activeCycleTask = Task.CompletedTask;

        public bool IsStopped => _isStopped;
        public bool IsTimerEnabled => _masterTimer.Enabled;

        // System health & de-duplicated alerting state
        private readonly Dictionary<string, DateTime> _fileLockFirstSeen = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _fileLockWarned = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _fileLockTimeoutAlerted = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HostCircuitState> _hostCircuitBreakers = new(StringComparer.OrdinalIgnoreCase);

        private string _lastFolderError = "";
        private string _lastConfigError = "";
        private bool _crashRecoveryRan = false;

        public event Action<string>? OnLog;

        public FolderMonitor(string inputFolder, string outputFolder, List<RptProfile> profiles)
            : this(inputFolder, outputFolder, profiles, null, null, null, null, null, useExternalState: true, null, null)
        {
        }

        public FolderMonitor(
            string inputFolder,
            string outputFolder,
            List<RptProfile> profiles,
            QueueEngine? queueEngine,
            EmailSender? emailSender,
            ProfileManager? profileManager,
            string? stagingFolderOverride,
            string? deadLetterConnectionString,
            bool useExternalState = false,
            DispatchMode? overrideDispatchMode = null,
            string? overrideTestRedirectEmail = null)
        {
            _inputFolder = inputFolder ?? "";
            _outputFolder = outputFolder ?? "";
            _profiles = profiles ?? new List<RptProfile>();
            _pdfProcessor = new PdfProcessor();
            _emailSender = emailSender ?? new EmailSender(_profiles);
            _queueEngine = queueEngine ?? new QueueEngine();
            _profileManager = profileManager ?? new ProfileManager();
            _stagingFolderOverride = stagingFolderOverride;
            _deadLetterConnectionString = deadLetterConnectionString;
            _useExternalState = useExternalState;
            _overrideDispatchMode = overrideDispatchMode;
            _overrideTestRedirectEmail = overrideTestRedirectEmail;

            _masterTimer = new System.Timers.Timer(10000);
            _masterTimer.Elapsed += OnMasterTimerElapsed;
        }

        public void Start()
        {
            _isStopped = false;
            string stagingDir = GetStagingDir();
            if (!Directory.Exists(stagingDir)) Directory.CreateDirectory(stagingDir);

            RecoverInterruptedSendingRecords();
            Log($"Started monitoring folder: {_inputFolder}");
            _masterTimer.Start();
        }

        public void Stop()
        {
            _isStopped = true;
            _masterTimer.Stop();
            Log("Stopped monitoring.");
        }

        public async Task StopGracefullyAsync(TimeSpan timeout)
        {
            Stop();
            var activeTask = _activeCycleTask;
            if (!activeTask.IsCompleted)
            {
                try
                {
                    await Task.WhenAny(activeTask, Task.Delay(timeout));
                }
                catch { }
            }
        }

        private string GetStagingDir() =>
            !string.IsNullOrWhiteSpace(_stagingFolderOverride)
                ? _stagingFolderOverride
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Staging");

        private async void OnMasterTimerElapsed(object? sender, ElapsedEventArgs e)
        {
            if (_isStopped) return;

            // Strict non-reentrant guard: never overlap two processing cycles
            if (Interlocked.CompareExchange(ref _cycleRunning, 1, 0) != 0)
                return;

            _masterTimer.Stop();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeCycleTask = tcs.Task;
            try
            {
                if (!_isStopped)
                {
                    await ProcessCycleAsync(DateTime.UtcNow, skipLicenseCheck: false);
                }
            }
            catch (Exception ex)
            {
                HipodocLogger.Error("FolderMonitor", $"Unhandled error in master timer cycle: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _cycleRunning, 0);
                tcs.TrySetResult();
                if (!_isStopped)
                {
                    _masterTimer.Start();
                }
            }
        }

        /// <summary>
        /// Executes one complete strict FIFO cycle:
        /// 1) Drain any due RETRY_WAIT / prior backlog records.
        /// 2) Process each PDF in InputFolder strictly ONE AT A TIME (Ingest -> Split -> Validate -> Dispatch -> Archive)
        ///    completing PDF #1 completely before touching PDF #2.
        /// </summary>
        public async Task ProcessCycleAsync(DateTime? utcNowOverride = null, bool skipLicenseCheck = false)
        {
            DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;

            // 1. Continuous License Enforcement
            if (!skipLicenseCheck)
            {
                var licCheck = LicenseValidator.TryValidate();
                if (!licCheck.IsValid)
                {
                    Log($"[CRITICAL] License is invalid ({licCheck.State}): {licCheck.Message}. Aborting folder monitoring.");
                    SystemStateManager.SetCommand("STOP");
                    SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "LICENSE_INVALID");
                    Stop();
                    return;
                }
            }

            // 2. Refresh external folders & dispatch settings if running in service/GUI mode
            DispatchMode dispatchMode = _overrideDispatchMode ?? DispatchMode.Live;
            string testRedirectEmail = _overrideTestRedirectEmail ?? "";

            if (_useExternalState)
            {
                try
                {
                    var curState = SystemStateManager.GetState();
                    _inputFolder = curState.InputFolder ?? "";
                    _outputFolder = curState.OutputFolder ?? "";
                    dispatchMode = DispatchPolicy.ParseDispatchMode(curState.DispatchMode);
                    testRedirectEmail = curState.TestRedirectEmail ?? "";
                }
                catch (Exception stateEx)
                {
                    ReportConfigErrorOnce($"Failed to read system state/dispatch mode: {stateEx.Message}");
                    return;
                }
            }

            // 3. Zero-Fallback Folder Health Check (never fall back to local folders)
            if (string.IsNullOrWhiteSpace(_inputFolder) || !Directory.Exists(_inputFolder))
            {
                ReportFolderErrorOnce($"Configured InputFolder '{_inputFolder}' is missing or unreachable. Ingestion and dispatch paused.");
                return;
            }

            if (string.IsNullOrWhiteSpace(_outputFolder))
            {
                ReportFolderErrorOnce("Configured OutputFolder is empty. Ingestion and dispatch paused.");
                return;
            }

            try
            {
                if (!Directory.Exists(_outputFolder))
                {
                    Directory.CreateDirectory(_outputFolder);
                }
            }
            catch (Exception dirEx)
            {
                ReportFolderErrorOnce($"Configured OutputFolder '{_outputFolder}' cannot be accessed/created: {dirEx.Message}");
                return;
            }

            ClearFolderErrorIfRecovered();

            // 4. Zero-Fallback Strict Profile Reload & Auto-Create Profile Archive Folders
            try
            {
                var latestProfiles = _profileManager.LoadProfilesStrict();
                _profiles.Clear();
                _profiles.AddRange(latestProfiles);
                DispatchPolicy.EnsureProfileArchiveFolders(_outputFolder, _profiles);
                ClearConfigErrorIfRecovered();
            }
            catch (Exception profEx)
            {
                ReportConfigErrorOnce($"Profile configuration error (cycle paused — stale profiles NOT used): {profEx.Message}");
                return;
            }

            // 5. Crash Recovery for interrupted SENDING rows (never blindly resend)
            if (!_crashRecoveryRan)
            {
                RecoverInterruptedSendingRecords();
            }

            // 6. Step A: Process any previously due RETRY_WAIT / backlog items in FIFO order first
            var dueBacklog = _queueEngine.GetDueBacklogAndRetries(nowUtc);
            if (dueBacklog.Count > 0)
            {
                await DispatchRecordsAsync(dueBacklog, nowUtc, dispatchMode, testRedirectEmail);
            }

            // 7. Step B: Strict 1-PDF-at-a-Time FIFO Queue over InputFolder
            await ProcessInputPdfsSequentiallyAsync(nowUtc, dispatchMode, testRedirectEmail);
        }

        public void RecoverInterruptedSendingRecords()
        {
            _crashRecoveryRan = true;
            try
            {
                var interrupted = _queueEngine.GetInterruptedSendingRecords();
                if (interrupted.Count == 0) return;

                string dateFolder = DateTime.Now.ToString("yyyy-MM-dd");
                foreach (var rec in interrupted)
                {
                    string profileFolder = DispatchPolicy.GetSafeProfileFolderName(rec.ProfileId);
                    string needsReviewDir = Path.Combine(_outputFolder, "Failed", "NeedsReview", profileFolder, dateFolder);
                    string finalPath = rec.FilePath;
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(rec.FilePath) && File.Exists(rec.FilePath))
                        {
                            string cleanName = DispatchPolicy.StripStagingGuidSuffix(Path.GetFileName(rec.FilePath));
                            finalPath = DispatchPolicy.MoveFileCollisionSafe(rec.FilePath, needsReviewDir, cleanName);
                        }
                    }
                    catch (Exception moveEx)
                    {
                        HipodocLogger.Error("FolderMonitor", $"Failed moving crash-interrupted file '{rec.FilePath}' to NeedsReview: {moveEx.Message}");
                    }

                    string msg = $"Record Id={rec.Id} (Doc '{rec.DocumentNumber}', To '{rec.EmailAddress}') was left in SENDING state during an unexpected shutdown. Quarantined to NeedsReview instead of auto-resending to prevent duplicate customer emails.";
                    HipodocLogger.LogStage("ERROR", "RECOVERY", rec.ProfileId, rec.DocumentNumber, rec.EmailAddress, "NEEDS_REVIEW", "CRASH-UNCERTAIN", msg);

                    RetryEngine.RecordDeadLetter(
                        filePath: finalPath,
                        siteCode: rec.SiteCode,
                        profileType: rec.ProfileId,
                        emailAddress: rec.EmailAddress,
                        documentNumber: rec.DocumentNumber,
                        failedStage: "RECOVERY",
                        errorCode: "CRASH-UNCERTAIN",
                        failureReason: msg,
                        retryCount: rec.RetryCount,
                        isPermanent: true,
                        customConnectionString: _deadLetterConnectionString);

                    _queueEngine.RemoveRecord(rec.Id);
                }
            }
            catch (Exception ex)
            {
                HipodocLogger.Error("FolderMonitor", $"Error during crash recovery check: {ex.Message}");
            }
        }

        private async Task ProcessInputPdfsSequentiallyAsync(DateTime nowUtc, DispatchMode dispatchMode, string testRedirectEmail)
        {
            List<string> orderedPdfFiles;
            try
            {
                // TopDirectoryOnly + strict FIFO ordering (CreationTimeUtc -> LastWriteTimeUtc -> Name)
                orderedPdfFiles = Directory.GetFiles(_inputFolder, "*.pdf", SearchOption.TopDirectoryOnly)
                    .Select(path => new FileInfo(path))
                    .OrderBy(fi => fi.CreationTimeUtc)
                    .ThenBy(fi => fi.LastWriteTimeUtc)
                    .ThenBy(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(fi => fi.FullName)
                    .ToList();
            }
            catch (Exception ex)
            {
                ReportFolderErrorOnce($"Failed to enumerate PDFs in InputFolder '{_inputFolder}': {ex.Message}");
                return;
            }

            // Clean up lock trackers for files that are gone
            var activeSet = new HashSet<string>(orderedPdfFiles, StringComparer.OrdinalIgnoreCase);
            foreach (var tracked in _fileLockFirstSeen.Keys.Where(k => !activeSet.Contains(k)).ToList())
            {
                _fileLockFirstSeen.Remove(tracked);
                _fileLockWarned.Remove(tracked);
                _fileLockTimeoutAlerted.Remove(tracked);
            }

            string corruptDir = Path.Combine(_outputFolder, "Failed", "Corrupt", DateTime.Now.ToString("yyyy-MM-dd"));

            // Strict sequential 1-PDF-at-a-time pipeline
            foreach (var file in orderedPdfFiles)
            {
                if (_isStopped)
                {
                    Log("Stop requested — halting before next PDF in queue.");
                    break;
                }

                string fileName = Path.GetFileName(file);

                // 1. Check exclusive file lock (Sage X3 may still be writing)
                try
                {
                    using var fs = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
                }
                catch (IOException)
                {
                    if (!_fileLockFirstSeen.TryGetValue(file, out var firstSeen))
                    {
                        _fileLockFirstSeen[file] = nowUtc;
                        firstSeen = nowUtc;
                    }

                    if (_fileLockWarned.Add(file))
                    {
                        HipodocLogger.LogStage("WARN", "INGESTION", "SYSTEM", fileName, "", "LOCKED", "FILE-LOCKED",
                            $"File '{fileName}' is locked by another process (still writing). Waiting until unlocked.");
                    }
                    else if ((nowUtc - firstSeen) >= DispatchPolicy.FileLockTimeout && _fileLockTimeoutAlerted.Add(file))
                    {
                        HipodocLogger.LogStage("ERROR", "INGESTION", "SYSTEM", fileName, "", "LOCK_TIMEOUT", "FILE-LOCK-TIMEOUT",
                            $"File '{fileName}' has remained locked for over {DispatchPolicy.FileLockTimeout.TotalMinutes:0} minutes. Operator investigation required.");
                    }
                    continue;
                }

                _fileLockFirstSeen.Remove(file);
                _fileLockWarned.Remove(file);
                _fileLockTimeoutAlerted.Remove(file);

                // 2. Validate non-zero size and %PDF- magic header
                if (!DispatchPolicy.HasValidPdfHeader(file, out string headerErr))
                {
                    QuarantineCorruptBatch(file, corruptDir, "PDF-CORRUPT",
                        $"File '{fileName}' failed PDF header validation: {headerErr}");
                    continue;
                }

                // 3. Ingest & Split THIS PDF only (assigning unique BatchId)
                string batchId = $"{DispatchPolicy.SanitizeFileName(Path.GetFileNameWithoutExtension(file))}_{Guid.NewGuid():N}";
                BatchProcessResult parseSummary;
                try
                {
                    HipodocLogger.LogStage("INFO", "INGESTION", "SYSTEM", fileName, "", "PROCESSING", "",
                        $"Ingesting PDF batch (FIFO): {fileName}");

                    parseSummary = _pdfProcessor.ProcessBatchPdf(
                        file,
                        _profiles,
                        _queueEngine,
                        inputFolder: _inputFolder,
                        outputFolder: _outputFolder,
                        stagingFolder: GetStagingDir(),
                        deadLetterConnectionString: _deadLetterConnectionString,
                        batchId: batchId);
                }
                catch (Exception ex)
                {
                    QuarantineCorruptBatch(file, corruptDir, "PARSE-ERROR",
                        $"Error parsing PDF batch '{fileName}': {ex.Message}");
                    continue;
                }

                // 4. Immediately complete ALL dispatches / archives / quarantines for THIS PDF before touching the next PDF!
                var batchRecords = _queueEngine.GetPendingEmailsForBatch(batchId);
                var dispatchStats = await DispatchRecordsAsync(batchRecords, nowUtc, dispatchMode, testRedirectEmail);

                HipodocLogger.LogStage("INFO", "BATCH", "SYSTEM", fileName, "", "BATCH_COMPLETE", "",
                    $"Completed PDF '{fileName}': Pages={parseSummary.TotalPages}, Sent={dispatchStats.Sent}, Skipped={parseSummary.SkippedCount}, Failed={parseSummary.QuarantinedCount + dispatchStats.DeadLettered}, RetryWait={dispatchStats.RetryScheduled}.");
            }
        }

        private void QuarantineCorruptBatch(string filePath, string corruptDir, string errorCode, string reason)
        {
            string fileName = Path.GetFileName(filePath);
            string finalPath = filePath;
            try
            {
                if (File.Exists(filePath))
                {
                    finalPath = DispatchPolicy.MoveFileCollisionSafe(filePath, corruptDir);
                }
            }
            catch (Exception moveEx)
            {
                HipodocLogger.LogStage("ERROR", "QUARANTINE", "SYSTEM", fileName, "", "FAILED", "MOVE-ERROR",
                    $"Could not move corrupt batch '{fileName}' to '{corruptDir}': {moveEx.Message}");
            }

            HipodocLogger.LogStage("ERROR", "PARSING", "SYSTEM", fileName, "", "QUARANTINED", errorCode,
                $"{reason} Moved to: {finalPath}");

            RetryEngine.RecordDeadLetter(
                filePath: finalPath,
                siteCode: "",
                profileType: "BATCH",
                emailAddress: "",
                documentNumber: fileName,
                failedStage: "PARSING",
                errorCode: errorCode,
                failureReason: reason,
                retryCount: 0,
                isPermanent: true,
                customConnectionString: _deadLetterConnectionString);
        }

        private async Task<DispatchPassStats> DispatchRecordsAsync(
            List<PendingEmail> records,
            DateTime nowUtc,
            DispatchMode dispatchMode,
            string testRedirectEmail)
        {
            var stats = new DispatchPassStats();
            if (records == null || records.Count == 0) return stats;

            string dateFolder = DateTime.Now.ToString("yyyy-MM-dd");

            // Quarantine any malformed queue rows immediately so they never stick forever in SQLite
            var validRecords = new List<PendingEmail>();
            foreach (var rec in records)
            {
                if (string.IsNullOrWhiteSpace(rec.EmailAddress) ||
                    string.IsNullOrWhiteSpace(rec.ProfileId) ||
                    string.IsNullOrWhiteSpace(rec.SiteCode))
                {
                    QuarantineDeadLetterRecord(rec, dateFolder, "DISPATCH", "QUEUE-RECORD-INVALID",
                        $"Queued record Id={rec.Id} is missing required SiteCode ('{rec.SiteCode}'), ProfileId ('{rec.ProfileId}'), or EmailAddress ('{rec.EmailAddress}').");
                    stats.DeadLettered++;
                    continue;
                }
                validRecords.Add(rec);
            }

            if (validRecords.Count == 0) return stats;

            // Preserve FIFO insertion order (Min Id of each group) while isolating by (BatchId, Site, Profile, Email)
            var grouped = validRecords
                .GroupBy(p => new
                {
                    Batch = (p.BatchId ?? "").Trim(),
                    Site = p.SiteCode.Trim().ToUpperInvariant(),
                    Profile = p.ProfileId.Trim().ToUpperInvariant(),
                    Email = p.EmailAddress.Trim().ToLowerInvariant()
                })
                .OrderBy(g => g.Min(x => x.Id))
                .ToList();

            foreach (var group in grouped)
            {
                var groupList = group.OrderBy(x => x.Id).ToList();

                // Check per-host SMTP Circuit Breaker (only in non-DRY_RUN modes)
                if (dispatchMode != DispatchMode.DryRun)
                {
                    var matched = _profiles.FirstOrDefault(p => string.Equals(p.Id?.Trim(), group.Key.Profile, StringComparison.OrdinalIgnoreCase));
                    if (matched?.SmtpConfig != null)
                    {
                        string hostKey = DispatchPolicy.GetHostKey(matched.SmtpConfig);
                        if (IsCircuitOpen(hostKey, nowUtc))
                        {
                            stats.CircuitSkipped += groupList.Count;
                            continue;
                        }
                    }
                }

                // Transition to SENDING before external I/O (crash-safe boundary)
                _queueEngine.MarkSending(groupList.Select(r => r.Id));

                DispatchResult result = await _emailSender.SendGroupAsync(groupList, dispatchMode, testRedirectEmail);

                if (result.Success)
                {
                    if (!string.IsNullOrWhiteSpace(result.HostKey))
                    {
                        ResetCircuit(result.HostKey);
                    }

                    foreach (var record in groupList)
                    {
                        string profileFolder = DispatchPolicy.GetSafeProfileFolderName(record.ProfileId);
                        string archiveDir = Path.Combine(_outputFolder, "Archive", profileFolder, dateFolder);
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(record.FilePath) && File.Exists(record.FilePath))
                            {
                                string cleanName = DispatchPolicy.StripStagingGuidSuffix(Path.GetFileName(record.FilePath));
                                DispatchPolicy.MoveFileCollisionSafe(record.FilePath, archiveDir, cleanName);
                            }
                        }
                        catch (Exception ex)
                        {
                            HipodocLogger.Error("FolderMonitor", $"Sent email but failed moving '{record.FilePath}' to Archive: {ex.Message}");
                        }
                        finally
                        {
                            _queueEngine.RemoveRecord(record.Id);
                        }
                        stats.Sent++;
                    }
                }
                else if (result.Disposition == FailureDisposition.Transient)
                {
                    if (result.TripCircuitBreaker && !string.IsNullOrWhiteSpace(result.HostKey))
                    {
                        RecordCircuitFailure(result.HostKey, nowUtc, immediateOpen: false, result.ErrorCode);
                    }

                    foreach (var record in groupList)
                    {
                        int nextRetry = record.RetryCount + 1;
                        int maxRetries = Math.Max(0, record.MaxRetries);

                        if (nextRetry <= maxRetries)
                        {
                            TimeSpan delay = DispatchPolicy.GetRetryDelay(nextRetry);
                            DateTime nextUtc = nowUtc + delay;
                            _queueEngine.MarkRetryWait(record.Id, nextRetry, nextUtc, result.ErrorCode, result.Message);

                            HipodocLogger.LogStage("WARN", "RETRY", record.ProfileId, record.DocumentNumber, record.EmailAddress,
                                "RETRY_SCHEDULED", result.ErrorCode,
                                $"Transient failure ({result.ErrorCode}). Scheduled retry {nextRetry}/{maxRetries} in {delay.TotalMinutes:0.#} min (at {nextUtc:yyyy-MM-dd HH:mm:ss} UTC).");
                            stats.RetryScheduled++;
                        }
                        else
                        {
                            QuarantineDeadLetterRecord(record, dateFolder, "DISPATCH", "RETRY-EXHAUSTED",
                                $"Max retries ({maxRetries}) exhausted. Last error [{result.ErrorCode}]: {result.Message}");
                            stats.DeadLettered++;
                        }
                    }
                }
                else
                {
                    if (result.TripCircuitBreaker && !string.IsNullOrWhiteSpace(result.HostKey))
                    {
                        RecordCircuitFailure(result.HostKey, nowUtc, immediateOpen: true, result.ErrorCode);
                    }

                    foreach (var record in groupList)
                    {
                        QuarantineDeadLetterRecord(record, dateFolder, result.Stage, result.ErrorCode, result.Message);
                        stats.DeadLettered++;
                    }
                }
            }

            return stats;
        }

        private void QuarantineDeadLetterRecord(
            PendingEmail record,
            string dateFolder,
            string stage,
            string errorCode,
            string reason)
        {
            string profileFolder = DispatchPolicy.GetSafeProfileFolderName(record.ProfileId);
            string failedPermDir = Path.Combine(_outputFolder, "Failed", "Permanent", profileFolder, dateFolder);
            string finalPath = record.FilePath;
            try
            {
                if (!string.IsNullOrWhiteSpace(record.FilePath) && File.Exists(record.FilePath))
                {
                    string cleanName = DispatchPolicy.StripStagingGuidSuffix(Path.GetFileName(record.FilePath));
                    finalPath = DispatchPolicy.MoveFileCollisionSafe(record.FilePath, failedPermDir, cleanName);
                }
            }
            catch (Exception moveEx)
            {
                HipodocLogger.Error("FolderMonitor", $"Failed moving dead-letter file '{record.FilePath}' to Failed\\Permanent: {moveEx.Message}");
            }
            finally
            {
                _queueEngine.RemoveRecord(record.Id);
            }

            HipodocLogger.LogStage("ERROR", string.IsNullOrWhiteSpace(stage) ? "DISPATCH" : stage,
                record.ProfileId, record.DocumentNumber, record.EmailAddress, "DEAD_LETTER", errorCode,
                $"Permanently quarantined (0 further retries): {reason} File: {finalPath}");

            RetryEngine.RecordDeadLetter(
                filePath: finalPath,
                siteCode: record.SiteCode,
                profileType: record.ProfileId,
                emailAddress: record.EmailAddress,
                documentNumber: record.DocumentNumber,
                failedStage: string.IsNullOrWhiteSpace(stage) ? "DISPATCH" : stage,
                errorCode: errorCode,
                failureReason: reason,
                retryCount: record.RetryCount,
                isPermanent: true,
                customConnectionString: _deadLetterConnectionString);
        }

        public bool IsCircuitOpen(string hostKey, DateTime nowUtc)
        {
            if (!_hostCircuitBreakers.TryGetValue(hostKey, out var state)) return false;
            if (!state.OpenUntilUtc.HasValue) return false;

            if (nowUtc < state.OpenUntilUtc.Value)
            {
                if (!state.OpenLogged)
                {
                    state.OpenLogged = true;
                    HipodocLogger.LogStage("WARN", "CIRCUIT_BREAKER", "SYSTEM", "", "", "PAUSED", "SMTP-CIRCUIT-OPEN",
                        $"SMTP circuit breaker OPEN for '{hostKey}' until {state.OpenUntilUtc.Value:HH:mm:ss} UTC. Dispatch to this host paused.");
                }
                return true;
            }

            state.OpenUntilUtc = null;
            state.OpenLogged = false;
            state.ConsecutiveFailures = 0;
            return false;
        }

        private void RecordCircuitFailure(string hostKey, DateTime nowUtc, bool immediateOpen, string errorCode)
        {
            if (!_hostCircuitBreakers.TryGetValue(hostKey, out var state))
            {
                state = new HostCircuitState();
                _hostCircuitBreakers[hostKey] = state;
            }

            state.ConsecutiveFailures++;
            if (immediateOpen || state.ConsecutiveFailures >= DispatchPolicy.CircuitBreakerThreshold)
            {
                state.OpenUntilUtc = nowUtc + DispatchPolicy.CircuitBreakerCooldown;
                state.OpenLogged = false;
                HipodocLogger.LogStage("ERROR", "CIRCUIT_BREAKER", "SYSTEM", "", "", "TRIPPED", errorCode,
                    $"SMTP circuit breaker TRIPPED for '{hostKey}' ({errorCode}). Pausing host dispatch for {DispatchPolicy.CircuitBreakerCooldown.TotalMinutes:0} minutes.");
            }
        }

        private void ResetCircuit(string hostKey)
        {
            if (_hostCircuitBreakers.Remove(hostKey))
            {
                HipodocLogger.LogStage("INFO", "CIRCUIT_BREAKER", "SYSTEM", "", "", "RECOVERED", "",
                    $"SMTP host '{hostKey}' recovered; circuit breaker reset.");
            }
        }

        private void ReportFolderErrorOnce(string message)
        {
            if (!string.Equals(_lastFolderError, message, StringComparison.Ordinal))
            {
                _lastFolderError = message;
                HipodocLogger.LogStage("ERROR", "SYSTEM", "WORKER", "", "", "PAUSED", "FOLDER-UNREACHABLE", message);
            }
        }

        private void ClearFolderErrorIfRecovered()
        {
            if (!string.IsNullOrEmpty(_lastFolderError))
            {
                _lastFolderError = "";
                HipodocLogger.LogStage("INFO", "SYSTEM", "WORKER", "", "", "RECOVERED", "",
                    $"Input/Output folders recovered: Input='{_inputFolder}' | Output='{_outputFolder}'.");
            }
        }

        private void ReportConfigErrorOnce(string message)
        {
            if (!string.Equals(_lastConfigError, message, StringComparison.Ordinal))
            {
                _lastConfigError = message;
                HipodocLogger.LogStage("ERROR", "CONFIG", "WORKER", "", "", "PAUSED", "CONFIG-CORRUPT", message);
            }
        }

        private void ClearConfigErrorIfRecovered()
        {
            if (!string.IsNullOrEmpty(_lastConfigError))
            {
                _lastConfigError = "";
                HipodocLogger.LogStage("INFO", "CONFIG", "WORKER", "", "", "RECOVERED", "",
                    $"Profile configuration recovered ({_profiles.Count} valid profile(s) loaded).");
            }
        }

        private void Log(string message)
        {
            OnLog?.Invoke($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}");
            HipodocLogger.Info("FolderMonitor", message);
        }
    }
}
