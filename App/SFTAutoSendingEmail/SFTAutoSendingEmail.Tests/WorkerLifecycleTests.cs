using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AutoEmailer;

namespace SFTAutoSendingEmail.Tests;

public class WorkerLifecycleTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _inputDir;
    private readonly string _outputDir;
    private readonly string _stagingDir;
    private readonly string _dbConnStr;

    public WorkerLifecycleTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"hipo_lifecycle_test_{Guid.NewGuid():N}");
        _inputDir = Path.Combine(_rootDir, "Input");
        _outputDir = Path.Combine(_rootDir, "Output");
        _stagingDir = Path.Combine(_rootDir, "Staging");
        Directory.CreateDirectory(_inputDir);
        Directory.CreateDirectory(_outputDir);
        Directory.CreateDirectory(_stagingDir);

        string dbPath = Path.Combine(_rootDir, "lifecycle_test.db");
        _dbConnStr = $"Data Source={dbPath};Pooling=False;";
        DatabaseManager.InitializeSchema(_dbConnStr);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
                Directory.Delete(_rootDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void IsWorkerOnline_ReturnsFalse_WhenStatusIsOfflineEvenWithFreshHeartbeat()
    {
        var now = new DateTime(2026, 12, 4, 14, 0, 0);
        var state = new SystemState
        {
            CurrentStatus = "OFFLINE",
            LastHeartbeat = now.AddSeconds(-1).ToString("o"),
            WorkerPid = 12345
        };

        bool online = SystemStateManager.IsWorkerOnline(state, nowOverride: now, isProcessAliveCheck: _ => true);
        Assert.False(online);
    }

    [Fact]
    public void IsWorkerOnline_ReturnsFalse_WhenHeartbeatIsStale()
    {
        var now = new DateTime(2026, 12, 4, 14, 0, 0);
        var state = new SystemState
        {
            CurrentStatus = "RUNNING",
            LastHeartbeat = now.AddSeconds(-35).ToString("o"),
            WorkerPid = 12345
        };

        bool online = SystemStateManager.IsWorkerOnline(state, nowOverride: now, isProcessAliveCheck: _ => true);
        Assert.False(online);
    }

    [Fact]
    public void IsWorkerOnline_ReturnsFalse_WhenWorkerProcessExited()
    {
        var now = new DateTime(2026, 12, 4, 14, 0, 0);
        var state = new SystemState
        {
            CurrentStatus = "RUNNING",
            LastHeartbeat = now.AddSeconds(-2).ToString("o"),
            WorkerPid = 12345
        };

        bool online = SystemStateManager.IsWorkerOnline(state, nowOverride: now, isProcessAliveCheck: _ => false);
        Assert.False(online);
    }

    [Fact]
    public void IsWorkerOnline_ReturnsTrue_WhenRunningWithFreshHeartbeatAndLiveProcess()
    {
        var now = new DateTime(2026, 12, 4, 14, 0, 0);
        var state = new SystemState
        {
            CurrentStatus = "RUNNING",
            LastHeartbeat = now.AddSeconds(-3).ToString("o"),
            WorkerPid = 12345
        };

        bool online = SystemStateManager.IsWorkerOnline(state, nowOverride: now, isProcessAliveCheck: pid => pid == 12345);
        Assert.True(online);
    }

    [Fact]
    public void ShouldTerminateOnStopCommand_ExitsDetachedWorker_KeepsWindowsServiceInStandby()
    {
        Assert.True(HipodocWorker.ShouldTerminateOnStopCommand(isWindowsService: false));
        Assert.False(HipodocWorker.ShouldTerminateOnStopCommand(isWindowsService: true));
    }

    [Fact]
    public async Task FolderMonitor_StopGracefullyAsync_DisablesTimerAndStaysStopped()
    {
        var profiles = new List<RptProfile>();
        var queue = new QueueEngine(_dbConnStr);
        var fakeTransport = new FakeSmtpTransport();
        var sender = new EmailSender(profiles, fakeTransport);
        var monitor = new FolderMonitor(
            _inputDir,
            _outputDir,
            profiles,
            queueEngine: queue,
            emailSender: sender,
            profileManager: new ProfileManager(Path.Combine(_rootDir, "profiles.json")),
            stagingFolderOverride: _stagingDir,
            deadLetterConnectionString: _dbConnStr,
            useExternalState: false);

        monitor.Start();
        Assert.False(monitor.IsStopped);
        Assert.True(monitor.IsTimerEnabled);

        await monitor.StopGracefullyAsync(TimeSpan.FromSeconds(2));
        Assert.True(monitor.IsStopped);
        Assert.False(monitor.IsTimerEnabled);
    }
}
