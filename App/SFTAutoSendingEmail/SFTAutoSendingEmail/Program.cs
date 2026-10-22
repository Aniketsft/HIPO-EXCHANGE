using Microsoft.Extensions.Hosting;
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
        if (args.Contains("--service"))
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

            bool createdNew;
            using var mutex = new System.Threading.Mutex(true, @"Global\HIPODocs_Background_Worker_Mutex", out createdNew);
            if (!createdNew)
            {
                Console.WriteLine("[INFO] Another worker instance is already running. Exiting.");
                return;
            }

            Host.CreateDefaultBuilder(args)
                .UseWindowsService(options =>
                {
                    options.ServiceName = "HIPODocs";
                })
                .ConfigureServices(services => services.AddHostedService<HipodocWorker>())
                .Build()
                .Run();
        }
        else
        {
            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            ApplicationConfiguration.Initialize();
            AppResources.Initialize();
            Application.Run(new Form1());
        }
    }    
}
