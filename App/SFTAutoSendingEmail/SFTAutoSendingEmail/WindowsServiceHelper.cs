using System;
using System.Linq;
using System.ServiceProcess;

namespace AutoEmailer
{
    /// <summary>
    /// Helper for inspecting and starting the installed HIPODocs Windows Service from the WinForms GUI.
    /// </summary>
    public static class WindowsServiceHelper
    {
        public const string ServiceName = "HIPODocs";

        public static bool IsServiceInstalled()
        {
            try
            {
                return ServiceController.GetServices()
                    .Any(s => string.Equals(s.ServiceName, ServiceName, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }

        public static ServiceControllerStatus? GetServiceStatus()
        {
            try
            {
                using var sc = new ServiceController(ServiceName);
                return sc.Status;
            }
            catch
            {
                return null;
            }
        }

        public static bool TryStartService(TimeSpan timeout, out string errorMessage)
        {
            errorMessage = "";
            try
            {
                using var sc = new ServiceController(ServiceName);
                if (sc.Status == ServiceControllerStatus.Running)
                {
                    return true;
                }

                if (sc.Status == ServiceControllerStatus.StartPending)
                {
                    sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
                    return sc.Status == ServiceControllerStatus.Running;
                }

                if (sc.Status == ServiceControllerStatus.StopPending)
                {
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
                }

                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
                return sc.Status == ServiceControllerStatus.Running;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }
    }
}
