using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace AutoEmailer
{
    public class HipodocWorker : BackgroundService
    {
        private readonly IHostApplicationLifetime _appLifetime;
        private readonly Func<bool> _isWindowsServiceCheck;
        private FolderMonitor? _folderMonitor;
        private bool _isRunning = false;
        private string _lastStartupBlockReason = "";
        private string _lastLicenseBlockReason = "";

        public HipodocWorker(IHostApplicationLifetime appLifetime)
            : this(appLifetime, WindowsServiceHelpers.IsWindowsService)
        {
        }

        public HipodocWorker(IHostApplicationLifetime appLifetime, Func<bool> isWindowsServiceCheck)
        {
            _appLifetime = appLifetime ?? throw new ArgumentNullException(nameof(appLifetime));
            _isWindowsServiceCheck = isWindowsServiceCheck ?? WindowsServiceHelpers.IsWindowsService;
        }

        /// <summary>
        /// Determines whether a STOP command should terminate the worker host process.
        /// Detached GUI-launched workers exit cleanly on Stop Engine; installed Windows Services remain in standby.
        /// </summary>
        public static bool ShouldTerminateOnStopCommand(bool isWindowsService) => !isWindowsService;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            bool isWindowsService = _isWindowsServiceCheck();
            bool shouldStopHost = false;
            bool isFirstTick = true;
            string exitStatus = "OFFLINE";

            HipodocLogger.Info("Worker", $"Worker started. PID: {Environment.ProcessId}. Mode: {(isWindowsService ? "Windows Service" : "Detached Background Service")}. DataDir: '{AppPaths.DataDirectory}'");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // 1. Continuous License Validation (Gate 1 & Gate 2)
                    var lic = LicenseValidator.TryValidate();
                    var state = SystemStateManager.GetState();

                    var action = ServiceStartupPolicy.Evaluate(
                        isWindowsService: isWindowsService,
                        isFirstTick: isFirstTick,
                        isLicenseValid: lic.IsValid,
                        engineCommand: state.EngineCommand,
                        isMonitorRunning: _isRunning);

                    switch (action)
                    {
                        case WorkerTickAction.LockLicenseInvalidStandby:
                        {
                            if (_isRunning && _folderMonitor != null)
                            {
                                await _folderMonitor.StopGracefullyAsync(TimeSpan.FromSeconds(10));
                                _folderMonitor = null;
                                _isRunning = false;
                            }
                            if (!string.Equals(state.EngineCommand, "STOP", StringComparison.OrdinalIgnoreCase))
                            {
                                SystemStateManager.SetCommand("STOP");
                            }
                            SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "LICENSE_INVALID", Environment.ProcessId);

                            string licMsg = $"License is invalid ({lic.State}): {lic.Message}. Windows Service is locked in LICENSE_INVALID standby — folder monitoring is disabled.";
                            if (!string.Equals(_lastLicenseBlockReason, licMsg, StringComparison.Ordinal))
                            {
                                _lastLicenseBlockReason = licMsg;
                                HipodocLogger.LogStage("ERROR", "LICENSE", "WORKER", "", "", "LICENSE_INVALID", "LICENSE-BLOCKED", licMsg);
                            }
                            break;
                        }

                        case WorkerTickAction.LockLicenseInvalidAndExit:
                        {
                            HipodocLogger.Error("Worker", $"License is invalid ({lic.State}): {lic.Message}. Terminating detached worker process.");
                            SystemStateManager.SetCommand("STOP");
                            if (_isRunning && _folderMonitor != null)
                            {
                                await _folderMonitor.StopGracefullyAsync(TimeSpan.FromSeconds(10));
                                _folderMonitor = null;
                                _isRunning = false;
                            }
                            exitStatus = "LICENSE_INVALID";
                            shouldStopHost = true;
                            break;
                        }

                        case WorkerTickAction.NormalizeKillToStopAndStandby:
                        {
                            _lastLicenseBlockReason = "";
                            if (_isRunning && _folderMonitor != null)
                            {
                                await _folderMonitor.StopGracefullyAsync(TimeSpan.FromSeconds(15));
                                _folderMonitor = null;
                                _isRunning = false;
                            }
                            SystemStateManager.SetCommand("STOP");
                            SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "STOPPED", Environment.ProcessId);
                            HipodocLogger.Warn("Worker", "Normalized stale KILL command to STOP in Windows Service mode; remaining in standby.");
                            break;
                        }

                        case WorkerTickAction.ExitOnKill:
                        {
                            HipodocLogger.Info("Worker", "Received KILL command. Terminating detached worker process.");
                            shouldStopHost = true;
                            break;
                        }

                        case WorkerTickAction.KeepRunning:
                        {
                            _lastLicenseBlockReason = "";
                            SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "RUNNING", Environment.ProcessId);
                            break;
                        }

                        case WorkerTickAction.StartMonitor:
                        {
                            _lastLicenseBlockReason = "";
                            SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "STOPPED", Environment.ProcessId);

                            // Zero-fallback folder enforcement: never fall back to local default Input/Output directories
                            if (string.IsNullOrWhiteSpace(state.InputFolder) || string.IsNullOrWhiteSpace(state.OutputFolder))
                            {
                                string blockMsg = "InputFolder and OutputFolder must be explicitly configured before starting the engine. Local fallback folders are disabled.";
                                if (_lastStartupBlockReason != blockMsg)
                                {
                                    _lastStartupBlockReason = blockMsg;
                                    HipodocLogger.LogStage("ERROR", "SERVICE", "WORKER", "", "", "BLOCKED", "FOLDERS-NOT-CONFIGURED", blockMsg);
                                }
                                break;
                            }

                            List<RptProfile> profiles;
                            try
                            {
                                var profileManager = new ProfileManager();
                                profiles = profileManager.LoadProfilesStrict();
                            }
                            catch (Exception profEx)
                            {
                                string blockMsg = $"Cannot start engine — profile validation failed: {profEx.Message}";
                                if (_lastStartupBlockReason != blockMsg)
                                {
                                    _lastStartupBlockReason = blockMsg;
                                    HipodocLogger.LogStage("ERROR", "SERVICE", "WORKER", "", "", "BLOCKED", "CONFIG-CORRUPT", blockMsg);
                                }
                                break;
                            }

                            // Defense-in-depth: re-verify license right before starting FolderMonitor
                            var finalLic = LicenseValidator.TryValidate();
                            if (!finalLic.IsValid)
                            {
                                SystemStateManager.SetCommand("STOP");
                                SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "LICENSE_INVALID", Environment.ProcessId);
                                break;
                            }

                            _lastStartupBlockReason = "";
                            _folderMonitor = new FolderMonitor(state.InputFolder, state.OutputFolder, profiles);
                            _folderMonitor.Start();
                            _isRunning = true;
                            SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "RUNNING", Environment.ProcessId);

                            string startReason = isFirstTick && isWindowsService
                                ? "Engine AUTO-RESUMED after Windows Service startup (persisted state was START)"
                                : "Engine STARTED";
                            HipodocLogger.LogStage("INFO", "SERVICE", "WORKER", "", "", "RUNNING", "",
                                $"{startReason} ({state.DispatchMode}). Monitoring Input: '{state.InputFolder}' | Output: '{state.OutputFolder}'");
                            break;
                        }

                        case WorkerTickAction.StopMonitorAndStandby:
                        {
                            if (!string.IsNullOrEmpty(_lastLicenseBlockReason))
                            {
                                _lastLicenseBlockReason = "";
                                HipodocLogger.LogStage("INFO", "LICENSE", "WORKER", "", "", "STOPPED", "",
                                    "Valid license detected. Windows Service unlocked into STOPPED (Standby) mode.");
                            }

                            if (_isRunning && _folderMonitor != null)
                            {
                                await _folderMonitor.StopGracefullyAsync(TimeSpan.FromSeconds(15));
                                _folderMonitor = null;
                                _isRunning = false;
                                HipodocLogger.LogStage("INFO", "SERVICE", "WORKER", "", "", "STOPPED", "", "Engine STOPPED by user.");
                            }
                            else if (isFirstTick && isWindowsService)
                            {
                                HipodocLogger.LogStage("INFO", "SERVICE", "WORKER", "", "", "STOPPED", "",
                                    "Windows Service started in STOPPED (Standby) mode (persisted state was STOP).");
                            }

                            SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "STOPPED", Environment.ProcessId);
                            break;
                        }

                        case WorkerTickAction.StopMonitorAndExit:
                        {
                            if (_isRunning && _folderMonitor != null)
                            {
                                await _folderMonitor.StopGracefullyAsync(TimeSpan.FromSeconds(15));
                                _folderMonitor = null;
                                _isRunning = false;
                                HipodocLogger.LogStage("INFO", "SERVICE", "WORKER", "", "", "STOPPED", "", "Engine STOPPED by user.");
                            }

                            HipodocLogger.Info("Worker", "Detached background worker exiting cleanly after Stop Engine command.");
                            shouldStopHost = true;
                            break;
                        }
                    }

                    isFirstTick = false;
                    if (shouldStopHost) break;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    HipodocLogger.Error("Worker", $"Worker error: {ex.Message}");
                }

                try
                {
                    await Task.Delay(1000, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }

            if (_isRunning && _folderMonitor != null)
            {
                try
                {
                    await _folderMonitor.StopGracefullyAsync(TimeSpan.FromSeconds(15));
                }
                catch { }
                _folderMonitor = null;
                _isRunning = false;
            }

            SystemStateManager.SetOffline(exitStatus);
            HipodocLogger.Info("Worker", $"Worker process shutdown complete (Status: {exitStatus}).");

            if (shouldStopHost && !stoppingToken.IsCancellationRequested)
            {
                _appLifetime.StopApplication();
            }
        }
    }
}
