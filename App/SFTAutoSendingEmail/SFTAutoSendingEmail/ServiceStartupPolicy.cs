using System;

namespace AutoEmailer
{
    public enum WorkerTickAction
    {
        KeepRunning = 0,
        StartMonitor = 1,
        StopMonitorAndStandby = 2,
        StopMonitorAndExit = 3,
        LockLicenseInvalidStandby = 4,
        LockLicenseInvalidAndExit = 5,
        NormalizeKillToStopAndStandby = 6,
        ExitOnKill = 7
    }

    /// <summary>
    /// Pure, deterministic state machine governing HipodocWorker behavior on every loop tick,
    /// including server reboot recovery (persisted START vs. STOP) and zero-gap license gating.
    /// </summary>
    public static class ServiceStartupPolicy
    {
        public static WorkerTickAction Evaluate(
            bool isWindowsService,
            bool isFirstTick,
            bool isLicenseValid,
            string? engineCommand,
            bool isMonitorRunning)
        {
            // Gate 1 (Absolute Priority): Never start or continue monitoring without a valid license.
            if (!isLicenseValid)
            {
                return isWindowsService
                    ? WorkerTickAction.LockLicenseInvalidStandby
                    : WorkerTickAction.LockLicenseInvalidAndExit;
            }

            string cmd = (engineCommand ?? "").Trim().ToUpperInvariant();

            if (cmd == "KILL")
            {
                // A Windows Service must never self-terminate on a stale KILL command left before reboot;
                // normalize it to STOP and remain in safe standby. Detached workers exit cleanly.
                return isWindowsService
                    ? WorkerTickAction.NormalizeKillToStopAndStandby
                    : WorkerTickAction.ExitOnKill;
            }

            if (cmd == "START")
            {
                return isMonitorRunning
                    ? WorkerTickAction.KeepRunning
                    : WorkerTickAction.StartMonitor;
            }

            // STOP or any unrecognized command defaults safely to stopped (fail-closed)
            return isWindowsService
                ? WorkerTickAction.StopMonitorAndStandby
                : WorkerTickAction.StopMonitorAndExit;
        }
    }
}
