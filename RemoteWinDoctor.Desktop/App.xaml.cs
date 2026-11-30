using System.Globalization;
using System.Windows;

namespace RemoteWinDoctor.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // On fa-IR Windows, .NET formats 15.85 as "15/85". The UI shows technical values
        // (GB, MHz, %), so format numbers invariantly regardless of the user's locale.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        // Run by the weekly Task Scheduler job: clean up silently and exit, without showing the window.
        if (e.Args.Contains("--maintenance"))
        {
            try
            {
                using var t = new RemoteWinDoctor.Services.NativeTarget(null, null, null);
                t.ClearDirectory(@"C:\Windows\Temp");
                t.ClearDirectory(t.UserTempPath());
                t.ClearDirectory(@"C:\Windows\SoftwareDistribution\Download");
                RemoteWinDoctor.Services.OptimizerNative.ReTrimDriveC(t);
            }
            catch { }
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }
}
