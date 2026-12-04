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
            string exitStatus = "OFFLINE";

            HipodocLogger.Info("Worker", $"Worker started. PID: {Environment.ProcessId}. Mode: {(isWindowsService ? "Windows Service" : "Detached Background Service")}");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // 1. Continuous License Validation
                    var lic = LicenseValidator.TryValidate();
                    if (!lic.IsValid)
                    {
                        HipodocLogger.Error("Worker", $"License is invalid ({lic.State}): {lic.Message}. Terminating worker process.");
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

                    SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), _isRunning ? "RUNNING" : "STOPPED", Environment.ProcessId);

                    var state = SystemStateManager.GetState();
                    string command = state.EngineCommand;

                    if (command == "KILL")
                    {
                        HipodocLogger.Info("Worker", "Received KILL command. Terminating worker process.");
                        shouldStopHost = true;
                        break;
                    }
                    else if (command == "START" && !_isRunning)
                    {
                        // Zero-fallback folder enforcement: never fall back to local default Input/Output directories
                        if (string.IsNullOrWhiteSpace(state.InputFolder) || string.IsNullOrWhiteSpace(state.OutputFolder))
                        {
                            string blockMsg = "InputFolder and OutputFolder must be explicitly configured before starting the engine. Local fallback folders are disabled.";
                            if (_lastStartupBlockReason != blockMsg)
                            {
                                _lastStartupBlockReason = blockMsg;
                                HipodocLogger.LogStage("ERROR", "SERVICE", "WORKER", "", "", "BLOCKED", "FOLDERS-NOT-CONFIGURED", blockMsg);
                            }
                            await Task.Delay(1000, stoppingToken);
                            continue;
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
                            await Task.Delay(1000, stoppingToken);
                            continue;
                        }

                        _lastStartupBlockReason = "";
                        _folderMonitor = new FolderMonitor(state.InputFolder, state.OutputFolder, profiles);
                        _folderMonitor.Start();
                        _isRunning = true;
                        SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "RUNNING", Environment.ProcessId);
                        HipodocLogger.LogStage("INFO", "SERVICE", "WORKER", "", "", "RUNNING", "",
                            $"Engine STARTED ({state.DispatchMode}). Monitoring Input: '{state.InputFolder}' | Output: '{state.OutputFolder}'");
                    }
                    else if (command == "STOP")
                    {
                        if (_isRunning && _folderMonitor != null)
                        {
                            await _folderMonitor.StopGracefullyAsync(TimeSpan.FromSeconds(15));
                            _folderMonitor = null;
                            _isRunning = false;
                            HipodocLogger.LogStage("INFO", "SERVICE", "WORKER", "", "", "STOPPED", "", "Engine STOPPED by user.");
                        }

                        if (ShouldTerminateOnStopCommand(isWindowsService))
                        {
                            HipodocLogger.Info("Worker", "Detached background worker exiting cleanly after Stop Engine command.");
                            shouldStopHost = true;
                            break;
                        }

                        SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "STOPPED", Environment.ProcessId);
                    }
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
