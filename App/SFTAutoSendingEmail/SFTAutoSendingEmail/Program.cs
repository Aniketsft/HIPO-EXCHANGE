using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using System;
using System.Windows.Forms;

namespace AutoEmailer;

static class Program
{
    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        // Ensure shared data directory exists and bootstrap SQLite database, schema, and migrations
        AppPaths.EnsureDataDirectoryExists();
        DatabaseManager.InitializeDatabase();

        if (args.Contains("--init-db-only"))
        {
            Console.WriteLine("[INFO] Database initialization complete.");
            return;
        }

        if (args.Contains("--service"))
        {
            bool isWindowsService = WindowsServiceHelpers.IsWindowsService();

            // For detached console/GUI launches, fail fast immediately if unlicensed.
            // For installed Windows Services, connect cleanly to Windows SCM first so
            // HipodocWorker holds locked LICENSE_INVALID standby without Error 1053 crash loops.
            if (!isWindowsService)
            {
                try
                {
                    LicenseValidator.Validate();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"\n[FATAL ERROR] LICENSE VALIDATION FAILED: {ex.Message}");
                    Console.WriteLine("The application will now terminate.");
                    Environment.Exit(-1);
                }
            }

            using var mutex = new System.Threading.Mutex(false, @"Global\HIPODocs_Background_Worker_Mutex");
            bool acquired = false;
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(3), false);
            }
            catch (System.Threading.AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                Console.WriteLine("[INFO] Another worker instance is already running. Exiting.");
                return;
            }

            try
            {
                Host.CreateDefaultBuilder(args)
                    .UseWindowsService(options =>
                    {
                        options.ServiceName = "HIPODocs";
                    })
                    .ConfigureServices(services => services.AddHostedService<HipodocWorker>())
                    .Build()
                    .Run();
            }
            finally
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch { }
            }
        }
        else
        {
            ApplicationConfiguration.Initialize();
            AppResources.Initialize();

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                MessageBox.Show($"Fatal startup error:\n\n{e.ExceptionObject}", "HIPO Docs Fatal Startup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

            try
            {
                Application.Run(new Form1());
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Application crashed on launch:\n\n{ex.Message}\n\nStack Trace:\n{ex.StackTrace}", "HIPO Docs Startup Crash", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }    
}
