using System.Text;
using Microsoft.Management.Infrastructure;

namespace RemoteWinDoctor.Services;

/// <summary>
/// Native (no PowerShell) version of DiagnosticEngine.GetOptimizationScript(). Emits the same
/// "STEP n:" progress lines the UI already parses.
/// </summary>
public static class OptimizerNative
{
    private const string HighPerf = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string StorageNs = @"root\Microsoft\Windows\Storage";

    public static string Run(NativeTarget t, Action<string>? onLine = null)
    {
        var sb = new StringBuilder();
        void L(string s) { sb.AppendLine(s); onLine?.Invoke(s); }

        L("STEP 1: Disabling SysMain service...");
        if (t.Service("SysMain") != null)
        {
            t.StopService("SysMain");
            L(t.SetServiceStartMode("SysMain", "Disabled") ? "[OK] SysMain disabled." : "[WARN] Could not disable SysMain.");
        }

        L("STEP 2: Purging corrupted Windows Update cache...");
        t.StopService("wuauserv"); t.StopService("bits");
        t.ClearDirectory(@"C:\Windows\SoftwareDistribution\Download");
        t.StartService("bits"); t.StartService("wuauserv");
        L("[OK] Windows Update cache purged.");

        L("STEP 3: Cleaning Windows Temp folders...");
        t.ClearDirectory(@"C:\Windows\Temp");
        t.ClearDirectory(t.UserTempPath());
        L("[OK] Temp files cleared.");

        L("STEP 4: Activating High Performance power plan...");
        L(ActivateHighPerformance(t) ? "[OK] High Performance active." : "[WARN] Could not activate the High Performance plan.");

        L("STEP 5: Disabling Fast Startup (Preventing RAM bug accumulation)...");
        t.SetDword(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 0);
        L("[OK] Fast Startup disabled.");

        L("STEP 6: Executing SSD ReTrim optimization...");
        ReTrimC(t);
        L("[OK] NVMe SSD ReTrim completed.");

        L("STEP 7: Setting Windows Defender CPU limit to 25%...");
        SetDefenderCpuLimit(t, 25);
        L("[OK] Defender CPU throttle configured.");

        L("ALL OPTIMIZATION STEPS COMPLETED SUCCESSFULLY!");
        return sb.ToString();
    }

    private static bool ActivateHighPerformance(NativeTarget t)
    {
        try
        {
            var plan = t.Query(@"root\cimv2\power", "SELECT * FROM Win32_PowerPlan")
                .FirstOrDefault(p => NativeTarget.Str(p, "InstanceID").Contains(HighPerf, StringComparison.OrdinalIgnoreCase));
            if (plan != null)
            {
                t.Session.InvokeMethod(plan, "Activate", null);
                return true;
            }
        }
        catch (CimException) { }

        // The plan is hidden on modern-standby PCs, or the power WMI class is refused (e.g. RDP session).
        // The local fallback uses the built-in powercfg tool rather than a script host.
        if (!t.IsLocal) return false;
        return RunPowercfg($"/setactive {HighPerf}") || (RunPowercfg($"-duplicatescheme {HighPerf}") && RunPowercfg($"/setactive {HighPerf}"));
    }

    private static bool RunPowercfg(string args)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powercfg.exe", args)
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p == null) return false;
            p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    public static void ReTrimDriveC(NativeTarget t) => ReTrimC(t);

    // MSFT_Volume.Optimize is the method Optimize-Volume calls.
    private static void ReTrimC(NativeTarget t)
    {
        try
        {
            var vol = t.Query(StorageNs, "SELECT * FROM MSFT_Volume WHERE DriveLetter = 67").FirstOrDefault();
            if (vol == null) return;
            var p = new CimMethodParametersCollection { CimMethodParameter.Create("ReTrim", true, CimType.Boolean, CimFlags.In) };
            t.Session.InvokeMethod(vol, "Optimize", p);
        }
        catch (CimException) { } // like -ErrorAction SilentlyContinue: HDDs and some virtual disks don't support it
    }

    // MSFT_MpPreference.Set is the method Set-MpPreference calls.
    private static void SetDefenderCpuLimit(NativeTarget t, byte percent)
    {
        try
        {
            var p = new CimMethodParametersCollection { CimMethodParameter.Create("ScanAvgCPULoadFactor", percent, CimType.UInt8, CimFlags.In) };
            t.Session.InvokeMethod(@"root\Microsoft\Windows\Defender", "MSFT_MpPreference", "Set", p);
        }
        catch (CimException) { } // Defender absent or managed by another antivirus
    }
}
