using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace AutoEmailer
{
    public class HipodocWorker : BackgroundService
    {
        private FolderMonitor? _folderMonitor;
        private bool _isRunning = false;
        private int? _parentPid;

        public HipodocWorker()
        {
            var args = Environment.GetCommandLineArgs();
            foreach (var arg in args)
            {
                if (arg.StartsWith("--parent-pid=", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(arg.Substring("--parent-pid=".Length), out int pid))
                    {
                        _parentPid = pid;
                    }
                }
            }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            HipodocLogger.Info("Worker", $"Worker started. PID: {Environment.ProcessId}. Monitored Parent PID: {_parentPid?.ToString() ?? "None"}");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // 1. Parent GUI Watchdog: Auto-terminate if GUI was closed or crashed
                    if (_parentPid.HasValue)
                    {
                        bool parentDead = false;
                        try
                        {
                            var parent = Process.GetProcessById(_parentPid.Value);
                            if (parent.HasExited) parentDead = true;
                        }
                        catch
                        {
                            parentDead = true;
                        }

                        if (parentDead)
                        {
                            HipodocLogger.Info("Worker", $"Parent GUI (PID {_parentPid}) exited. Auto-terminating background worker.");
                            break;
                        }
                    }

                    // 2. Continuous License Validation: Auto-terminate if license is expired, missing, or clock rolled back
                    var lic = LicenseValidator.TryValidate();
                    if (!lic.IsValid)
                    {
                        HipodocLogger.Error("Worker", $"License is invalid ({lic.State}): {lic.Message}. Terminating worker process.");
                        SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "LICENSE_INVALID");
                        SystemStateManager.SetCommand("STOP");
                        if (_isRunning && _folderMonitor != null)
                        {
                            _folderMonitor.Stop();
                            _folderMonitor = null;
                            _isRunning = false;
                        }
                        break;
                    }

                    SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), _isRunning ? "RUNNING" : "STOPPED", Environment.ProcessId);
                    
                    var state = SystemStateManager.GetState();
                    string command = state.EngineCommand;

                    if (command == "KILL")
                    {
                        HipodocLogger.Info("Worker", "Received KILL command from GUI. Terminating worker process.");
                        break;
                    }
                    else if (command == "START" && !_isRunning)
                    {
                        var profileManager = new ProfileManager();
                        var profiles = profileManager.LoadProfiles();
                        string inputFolder = !string.IsNullOrWhiteSpace(state.InputFolder)
                            ? state.InputFolder
                            : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Input");
                        string outputFolder = !string.IsNullOrWhiteSpace(state.OutputFolder)
                            ? state.OutputFolder
                            : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Output");

                        _folderMonitor = new FolderMonitor(inputFolder, outputFolder, profiles);
                        _folderMonitor.Start();
                        _isRunning = true;
                        SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "RUNNING", Environment.ProcessId);
                        HipodocLogger.LogStage("INFO", "SERVICE", "WORKER", "", "", "RUNNING", "",
                            $"Engine STARTED. Monitoring Input: '{inputFolder}' | Archive: '{outputFolder}'");
                    }
                    else if (command == "STOP" && _isRunning)
                    {
                        _folderMonitor?.Stop();
                        _folderMonitor = null;
                        _isRunning = false;
                        SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "STOPPED", Environment.ProcessId);
                        HipodocLogger.LogStage("INFO", "SERVICE", "WORKER", "", "", "STOPPED", "", "Engine STOPPED.");
                    }
                }
                catch (Exception ex)
                {
                    HipodocLogger.Error("Worker", $"Worker error: {ex.Message}");
                }

                await Task.Delay(1000, stoppingToken);
            }

            if (_isRunning && _folderMonitor != null)
            {
                try
                {
                    _folderMonitor.Stop();
                }
                catch { }
                _folderMonitor = null;
                _isRunning = false;
            }

            SystemStateManager.SetHeartbeatAndStatus(DateTime.Now.ToString("o"), "OFFLINE");
            HipodocLogger.Info("Worker", "Worker process shutdown complete.");
        }
    }
}
