using System;
using System.Drawing;
using System.IO;
using System.Reflection;

namespace AutoEmailer
{
    public static class AppResources
    {
        public static Icon? AppIcon { get; private set; }

        public static void Initialize()
        {
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                using (Stream? stream = assembly.GetManifestResourceStream("AutoEmailer.app_icon.ico"))
                {
                    if (stream != null)
                    {
                        AppIcon = new Icon(stream);
                    }
                    else
                    {
                        HipodocLogger.Error("AppResources", "Could not find embedded resource: AutoEmailer.app_icon.ico");
                    }
                }
            }
            catch (Exception ex)
            {
                HipodocLogger.Error("AppResources", $"Failed to load embedded icon: {ex.Message}");
            }
        }
    }
}
